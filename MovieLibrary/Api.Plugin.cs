using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MovieLibrary;

// ── sidecar 插件化：主程序自己拉起/回收 sidecar，免 bat 编排 ─────────────────
// sidecar 与主程序同目录（<dataDir>/sidecar），用自带 venv 的 python 跑 server.py。
// 已在跑（用户手开或上次残留）就直接认领，不重复启动；只回收本进程拉起的子进程，
// 绝不 taskkill 别人的 python。
public static partial class Api
{
    private const string SidecarAutoStartKey = "sidecar_autostart";   // "0" 关闭跟随主程序
    private const string ListenPortKey = "listen_port";

    private static string DataDir =>
        Directory.GetParent(PostersDirStatic)?.FullName is { Length: > 0 } d ? d : AppContext.BaseDirectory;

    private static string SidecarDir => Path.Combine(DataDir, "sidecar");

    private static string? SidecarPython
    {
        get
        {
            var p = Path.Combine(SidecarDir, ".venv", "Scripts", "python.exe");
            return File.Exists(p) ? p : null;
        }
    }

    // 本进程拉起的 sidecar；null = 未由我们启动（外部实例或未安装）
    private static Process? _sidecarOwned;
    private static readonly SemaphoreSlim SidecarStartGate = new(1, 1);
    private static string SidecarLogPath => Path.Combine(SidecarDir, "sidecar.log");

    private static bool SidecarAutoStart(Db db) => db.GetSetting(SidecarAutoStartKey, "1").Trim() != "0";

    private static int SidecarPortOf(Db db)
    {
        var b = SidecarBase(db);
        if (Uri.TryCreate(b, UriKind.Absolute, out var u) && u.Port > 0) return u.Port;
        return 18999;
    }

    // 日志由 sidecar 自己写文件（SIDECAR_LOG），这里只读尾部；server.py 已把文件限制在 512KB 内
    private static string SidecarLogTailText(int lines = 12)
    {
        try
        {
            if (!File.Exists(SidecarLogPath)) return "";
            return string.Join("\n", File.ReadLines(SidecarLogPath).TakeLast(lines));
        }
        catch { return ""; }
    }

    // ── Job Object：主程序被强杀（taskkill /F、崩溃）时连同子进程树一起回收 ──────────
    // venv 的 python.exe 是转发 stub，真正的解释器是它的子进程；不入 Job 就会留下
    // “端口被占却不再应答”的僵尸（父进程没了，写日志的管道断了，请求线程卡死）。
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformation = 9;
    private static IntPtr _sidecarJob = IntPtr.Zero;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public JOBOBJECT_IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    // 入 Job 失败不阻断启动（老系统或已在 Job 内），只是失去“随主程序一起死”的保证
    private static void AttachToKillOnCloseJob(Process proc)
    {
        try
        {
            if (_sidecarJob == IntPtr.Zero)
            {
                _sidecarJob = CreateJobObject(IntPtr.Zero, null);
                if (_sidecarJob == IntPtr.Zero) { Log.Warn("CreateJobObject 失败，sidecar 不随主程序回收"); return; }
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                if (!SetInformationJobObject(_sidecarJob, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf(info)))
                    Log.Warn("SetInformationJobObject 失败，sidecar 不随主程序回收");
            }
            if (!AssignProcessToJobObject(_sidecarJob, proc.Handle))
                Log.Warn("AssignProcessToJobObject 失败，sidecar 不随主程序回收");
        }
        catch (Exception ex) { Log.Warn("sidecar 入 Job 失败：" + RootMsg(ex)); }
    }

    private static string SafeProcPath(Process p)
    {
        try { return p.MainModule?.FileName ?? ""; } catch { return ""; }
    }

    // 端口占用者：pid + 命令行（用 PowerShell 查，只在“探活失败又要启动”这条冷路径上跑）
    private static (int? pid, string cmd) PortOwner(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "$c=Get-NetTCPConnection -LocalPort " + port + " -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1;" +
                "if($c){$p=Get-CimInstance Win32_Process -Filter \"ProcessId=$($c.OwningProcess)\" -ErrorAction SilentlyContinue;" +
                "\"$($c.OwningProcess)|$($p.CommandLine)\"}");
            using var p = Process.Start(psi);
            if (p is null) return (null, "");
            var text = p.StandardOutput.ReadToEnd().Trim();
            try { p.WaitForExit(8000); } catch { }
            if (text.Length == 0) return (null, "");
            var i = text.IndexOf('|');
            var idPart = i > 0 ? text[..i] : text;
            return int.TryParse(idPart.Trim(), out var pid) ? (pid, i > 0 ? text[(i + 1)..] : "") : (null, "");
        }
        catch { return (null, ""); }
    }

    /// 回收上一轮遗留、仍占着端口的本插件进程。返回 null 表示端口可用，否则为不可处理的错误消息。
    private static string? ReclaimStaleListener(int port)
    {
        var (pid, cmd) = PortOwner(port);
        if (pid is null) return null;
        var mine = cmd.Contains(SidecarDir, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (!mine) mine = SafeProcPath(Process.GetProcessById(pid.Value)).StartsWith(SidecarDir, StringComparison.OrdinalIgnoreCase);
        }
        catch { }
        if (!mine)
        {
            var name = "";
            try { name = Path.GetFileName(SafeProcPath(Process.GetProcessById(pid.Value))); } catch { }
            return $"端口 {port} 被其他程序占用（pid {pid}{(name.Length > 0 ? "，" + name : "")}），请关闭它或在设置里改 sidecar 地址";
        }
        try
        {
            Process.GetProcessById(pid.Value).Kill(true);
        }
        catch { }
        // stub 父进程与真实解释器可能各占一份，凡是可执行文件在本插件目录下的 python 一起收
        foreach (var p in Process.GetProcessesByName("python"))
        {
            try
            {
                if (SafeProcPath(p).StartsWith(SidecarDir, StringComparison.OrdinalIgnoreCase)) p.Kill(true);
            }
            catch { }
            finally { try { p.Dispose(); } catch { } }
        }
        Log.Info($"回收遗留的 sidecar 进程（pid {pid}，端口 {port}）");
        Thread.Sleep(500);
        return null;
    }

    private static async Task<bool> SidecarProbeAsync(Db db, int timeoutMs = 3000)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
            using var resp = await SidecarHttp.GetAsync(SidecarBase(db) + "/v1/health", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// 服务未运行时尝试拉起并等待就绪（首次冷启动要编译全部 .pyc，留 90 秒）。返回 null 表示可用，否则为错误消息。
    private static async Task<string?> EnsureSidecarRunningAsync(Db db)
    {
        _sidecarCheckedAt = DateTime.MinValue;
        if (await SidecarHealthyAsync(db)) return null;
        await SidecarStartGate.WaitAsync();
        try
        {
            _sidecarCheckedAt = DateTime.MinValue;
            if (await SidecarHealthyAsync(db)) return null;
            if (!SidecarAutoStart(db))
                return "sidecar 未运行，且已关闭“跟随主程序自动启动”";
            var python = SidecarPython;
            if (python is null)
                return $"未找到 sidecar 运行环境（{Path.Combine("sidecar", ".venv", "Scripts", "python.exe")}），请先运行 sidecar/setup.bat";
            var script = Path.Combine(SidecarDir, "server.py");
            if (!File.Exists(script))
                return "未找到 sidecar/server.py，插件目录不完整";

            var port = SidecarPortOf(db);
            // 上一轮遗留的进程可能仍占着端口且已不再应答（Windows 的 SO_REUSEADDR 会让新进程
            // “绑上”同一个端口但收不到连接），必须先确认端口干净再启动
            var blocked = ReclaimStaleListener(port);
            if (blocked is not null) return blocked;

            var psi = new ProcessStartInfo(python)
            {
                WorkingDirectory = SidecarDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                // 不重定向标准输出：管道读端随主程序消失后，子进程写日志会卡死请求线程。
                // 改由 sidecar 自己写 sidecar.log（SIDECAR_LOG），主程序按需读尾部。
            };
            psi.ArgumentList.Add("server.py");
            psi.Environment["SIDECAR_PORT"] = port.ToString();
            psi.Environment["SIDECAR_LOG"] = SidecarLogPath;
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
            // 不继承主程序可能带的代理设置，sidecar 直连各站点
            psi.Environment.Remove("HTTP_PROXY");
            psi.Environment.Remove("HTTPS_PROXY");

            Process proc;
            try
            {
                proc = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回 null");
            }
            catch (Exception ex)
            {
                return "启动 sidecar 失败：" + RootMsg(ex);
            }
            AttachToKillOnCloseJob(proc);

            for (var i = 0; i < 90; i++)
            {
                await Task.Delay(1000);
                if (proc.HasExited)
                {
                    var tail = SidecarLogTailText(4).Replace("\n", " | ");
                    return $"sidecar 启动后立即退出（code {proc.ExitCode}）：{(tail.Length > 0 ? tail : "无输出，详见 sidecar/sidecar.log")}";
                }
                if (await SidecarProbeAsync(db, 2000))
                {
                    _sidecarOwned = proc;
                    _sidecarCheckedAt = DateTime.UtcNow;
                    _sidecarHealthy = true;
                    Log.Info($"已拉起 sidecar（pid {proc.Id}，端口 {port}）");
                    return null;
                }
            }
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            var (stuckPid, _) = PortOwner(port);
            return $"sidecar 已启动但 90 秒内未就绪，已回收该进程"
                + (stuckPid is not null ? $"；端口 {port} 仍被 pid {stuckPid} 占用" : "")
                + $"；日志尾部：{SidecarLogTailText(3).Replace("\n", " | ")}";
        }
        finally
        {
            SidecarStartGate.Release();
        }
    }

    /// 主程序退出前回收自己拉起的 sidecar；外部实例不动。
    public static void StopOwnedSidecar()
    {
        var p = _sidecarOwned;
        _sidecarOwned = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(true);
                p.WaitForExit(3000);
                Log.Info("已回收 sidecar 子进程");
            }
        }
        catch { }
        finally
        {
            try { p.Dispose(); } catch { }
            // 关闭 Job 句柄即回收整棵树（含 venv stub 转发出的真实解释器）
            if (_sidecarJob != IntPtr.Zero)
            {
                try { CloseHandle(_sidecarJob); } catch { }
                _sidecarJob = IntPtr.Zero;
            }
        }
    }

    // version.json 由 update-amane.sh 维护，是 sidecar/amane 版本的唯一事实源
    private static (string version, string amane) SidecarVersions()
    {
        try
        {
            var path = Path.Combine(SidecarDir, "version.json");
            if (!File.Exists(path)) return ("", "");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return (GetStr(doc.RootElement, "version") ?? "", GetStr(doc.RootElement, "amane") ?? "");
        }
        catch { return ("", ""); }
    }

    // /v1/health 回显运行中进程的版本；与 version.json 不一致 = 升级 amane 后旧进程还在跑
    private static async Task<(bool ok, string version, string amane)> SidecarHealthInfoAsync(Db db)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var resp = await SidecarHttp.GetAsync(SidecarBase(db) + "/v1/health", cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, "", "");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            return (true, GetStr(doc.RootElement, "version") ?? "", GetStr(doc.RootElement, "amane") ?? "");
        }
        catch { return (false, "", ""); }
    }

    private static DateTime _sidecarDriftLoggedAt = DateTime.MinValue;

    private static async Task<object> SidecarStatusPayloadAsync(Db db, bool healthy)
    {
        var (version, amane) = SidecarVersions();
        var (runOk, runVersion, runAmane) = healthy
            ? await SidecarHealthInfoAsync(db)
            : (false, "", "");
        var drift = runOk && amane.Length > 0 && runAmane.Length > 0 && runAmane != amane;
        if (drift && DateTime.UtcNow - _sidecarDriftLoggedAt > TimeSpan.FromMinutes(5))
        {
            _sidecarDriftLoggedAt = DateTime.UtcNow;
            Log.Warn($"sidecar 运行中的 amane 版本（{runAmane}）与目录内版本（{amane}）不一致，建议重启插件");
        }
        var owned = _sidecarOwned;
        var tail = SidecarLogTailText(12);
        return new
        {
            installed = File.Exists(Path.Combine(SidecarDir, "server.py")),
            venvReady = SidecarPython is not null,
            dir = SidecarDir,
            baseUrl = SidecarBase(db),
            port = SidecarPortOf(db),
            running = runOk,
            ownedByApp = owned is { HasExited: false },
            pid = owned is { HasExited: false } ? owned.Id : (int?)null,
            version,
            amane,
            runningVersion = runVersion,
            runningAmane = runAmane,
            drift,
            backend = BackendOf(db),
            autoStart = SidecarAutoStart(db),
            logTail = tail
        };
    }

    private static void MapSidecarPlugin(WebApplication app, Db db)
    {
        app.MapGet("/api/plugin/sidecar", async () =>
            Results.Ok(await SidecarStatusPayloadAsync(db, await SidecarHealthyAsync(db))));

        app.MapPost("/api/plugin/sidecar/start", async () =>
        {
            var err = await EnsureSidecarRunningAsync(db);
            var ok = err is null;
            return Results.Ok(new { ok, message = err ?? "sidecar 已就绪", data = await SidecarStatusPayloadAsync(db, ok) });
        });

        app.MapPost("/api/plugin/sidecar/stop", async () =>
        {
            var owned = _sidecarOwned;
            if (owned is null)
                return Results.Ok(new { ok = false, message = "该 sidecar 不是本程序启动的，请自行关闭", data = await SidecarStatusPayloadAsync(db, _sidecarHealthy) });
            StopOwnedSidecar();
            _sidecarCheckedAt = DateTime.MinValue;
            _sidecarHealthy = false;
            return Results.Ok(new { ok = true, message = "已停止 sidecar", data = await SidecarStatusPayloadAsync(db, false) });
        });

        app.MapPut("/api/plugin/sidecar/autostart", (SidecarAutoStartInput input) =>
        {
            db.SetSetting(SidecarAutoStartKey, input.Enable ? "1" : "0");
            return Results.Ok(new { ok = true, autoStart = SidecarAutoStart(db) });
        });
    }

    private record SidecarAutoStartInput(bool Enable);
}
