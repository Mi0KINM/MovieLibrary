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
        var migrated = Api.MigrateToMovieFolders(db, postersDir);
        migrated |= Api.MergeDuplicateMovieCodes(db, postersDir);
        if (migrated)
        {
            Log.Info("检测到数据迁移，本次启动跳过孤儿文件清理");
        }
        else
        {
            Api.PurgeOrphanFiles(db, postersDir);
        }
        Api.RepairMissingActorAvatars(db, postersDir);

        // 固定回环端口保持 origin 稳定，使主题/视图偏好在重启后仍可读取；被占用时退回随机端口
        // ML_PORT 环境变量供 v3 等多实例部署改端口（默认 8931，现有部署行为不变）
        var listenPort = int.TryParse(Environment.GetEnvironmentVariable("ML_PORT"), out var mp) && mp > 0 ? mp : 8931;
        var app = Api.Build(db, postersDir, listenPort);
        try
        {
            app.Start();
        }
        catch
        {
            app = Api.Build(db, postersDir, 0);
            app.Start();
        }
        var url = app.Urls.First();

        Application.Run(new MainForm(url, dataDir));

        app.StopAsync().GetAwaiter().GetResult();
        GC.KeepAlive(mutex);
    }
}