using Microsoft.Extensions.Hosting;

namespace MovieLibrary;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, "MovieLibrary.SingleInstance", out var firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("观影资料库已在运行中。", "观影资料库", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();

        var dataDir = Path.GetDirectoryName(Environment.ProcessPath)!;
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
        Api.CleanupRecycleBin(db, postersDir);
        Api.RepairMissingActorAvatars(db, postersDir);

        // 固定回环端口保持 origin 稳定，使主题/视图偏好在重启后仍可读取；被占用时退回随机端口
        var app = Api.Build(db, postersDir, 8931);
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

        // 回收站保留 7 天：启动时清理一次，运行期间每 6 小时再清理一次
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
            while (await timer.WaitForNextTickAsync())
            {
                try { Api.CleanupRecycleBin(db, postersDir); }
                catch (Exception ex) { Log.Error("回收站定时清理失败", ex); }
            }
        });

        Application.Run(new MainForm(url, dataDir));

        app.StopAsync().GetAwaiter().GetResult();
        GC.KeepAlive(mutex);
    }
}