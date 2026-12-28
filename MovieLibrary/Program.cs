using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;

namespace MovieLibrary;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        var dataDir = Path.GetDirectoryName(Environment.ProcessPath)!;

        // 单实例互斥量按数据目录命名：同目录仍互斥，不同部署目录（如 v3 多实例并存）互不干扰
        using var mutex = new Mutex(true,
            "MovieLibrary.SingleInstance." + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes(dataDir.ToLowerInvariant()))),
            out var firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("观影资料库已在运行中。", "观影资料库", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var postersDir = Path.Combine(dataDir, "posters");
        Directory.CreateDirectory(postersDir);
        var db = new Db(Path.Combine(dataDir, "movies.db"));
        // 演员关联表一次性回填：检索与聚合已从 movies.cast 切到 movie_actors，
        // 存量库必须先补齐，否则演员墙与演员筛选会集体空掉。属数据迁移，保持同步。
        Api.BackfillMovieActors(db);
        // 日中标签词典按版本播种进 tag_rules（INSERT OR IGNORE，不覆盖用户规则），
        // 之后所有写标签路径经 NormalizeTags 自动落中文
        Api.SeedTagDict(db);
        var migrated = Api.MigrateToMovieFolders(db, postersDir);
        migrated |= Api.MergeDuplicateMovieCodes(db, postersDir);
        // 封面目录改名放在重号合并之后：合并会消掉同番号的重复行，避免两行抢同一个番号目录
        migrated |= Api.MigratePosterFolders(db, postersDir);
        // 演员头像搬出 posters，与 posters 同级放 {数据目录}/actors（URL /actors/...）。
        // 必须先于后台的头像修复跑：修复按 avatar URL 找文件，URL 重写没完成会误判全库头像丢失
        var actorsDir = Path.Combine(dataDir, "actors");
        Directory.CreateDirectory(actorsDir);
        migrated |= Api.MigrateActorsDir(db, postersDir, actorsDir);
        // 孤儿清理与头像修复挪到后台线程：两者都要全目录扫 posters + 全量读 attachments。
        // 万级库下 posters 有十几万文件，实测枚举 4000 目录/8.8 万文件要 665ms，
        // 按当前 21.9 文件/片外推到 14000 片约 30.8 万文件 ≈ 2.3 秒，而这段时间窗口还没出现
        // （Application.Run 在其后），是启动慢的主因。数据迁移仍保持同步：它改的是 API
        // 要读的结构，必须先于服务启动完成。清理只删「未被引用」的孤儿文件，
        // 与并发的前端图片请求最坏情况是 404，不会误删在用资源。
        var skipPurge = migrated;
        _ = Task.Run(() =>
        {
            try
            {
                if (skipPurge) Log.Info("检测到数据迁移，本次启动跳过孤儿文件清理");
                else Api.PurgeOrphanFiles(db, postersDir);
                Api.RepairMissingActorAvatars(db, postersDir);
            }
            catch (Exception ex) { Log.Error("启动后台维护任务失败", ex); }
        });

        // 固定回环端口保持 origin 稳定，使主题/视图偏好在重启后仍可读取。
        // 优先级：ML_PORT 环境变量（多实例并存用）> 设置项 listen_port > 默认 8931；
        // 被占用时依次试 +1…+5（端口仍可预期），全占满才退回随机口。
        var listenPort = int.TryParse(Environment.GetEnvironmentVariable("ML_PORT"), out var mp) && mp > 0
            ? mp
            : int.TryParse(db.GetSetting("listen_port", ""), out var sp) && sp > 0 ? sp : 8931;
        WebApplication? app = null;
        foreach (var candidate in Enumerable.Range(0, 6).Select(i => listenPort + i).Append(0))
        {
            try
            {
                app = Api.Build(db, postersDir, candidate);
                app.Start();
                break;
            }
            catch
            {
                try { app?.StopAsync().GetAwaiter().GetResult(); } catch { }
                try { (app as IDisposable)?.Dispose(); } catch { }
                app = null;
            }
        }
        if (app is null) throw new InvalidOperationException("无法绑定任何回环端口");
        var url = app.Urls.First();

        // 每日自动备份轮询（10 分钟一查，跨日触发；与批前备份互斥共用 in-flight 标志）
        Api.StartAutoBackupLoop(db);
        Api.StartScheduleLoop(db);

        Application.Run(new MainForm(url, dataDir));

        app.StopAsync().GetAwaiter().GetResult();
        Api.StopOwnedSidecar();
        GC.KeepAlive(mutex);
    }
}