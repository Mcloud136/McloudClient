using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace McloudClient.Services;

/// <summary>
/// 内核进程管理：GUI 启动时若内核管道不可用则拉起 client-core 子进程，
/// 用 Job Object 绑定确保 GUI 退出时内核随之终止。服务模式（管道已存在）不重复拉起。
/// </summary>
public sealed class KernelService : IDisposable
{
    private Process? _kernel;
    private IntPtr _job = IntPtr.Zero;
    private bool _owned; // 是否由本 GUI 拉起（决定退出时是否终止）

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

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
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    /// <summary>探测内核管道是否已有服务端监听（短超时）。</summary>
    public static async Task<bool> IsKernelRunningAsync(string pipeName, int timeoutMs = 800)
    {
        try
        {
            using var probe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(timeoutMs);
            await probe.ConnectAsync(timeoutMs, cts.Token);
            return probe.IsConnected;
        }
        catch { return false; }
    }

    /// <summary>
    /// 确保内核运行：管道已存在则复用（服务模式）；否则拉起子进程并绑定 Job。
    /// 返回是否就绪。
    /// </summary>
    public async Task<bool> EnsureRunningAsync(string pipeName)
    {
        if (await IsKernelRunningAsync(pipeName))
        {
            _owned = false;
            return true;
        }

        var exe = ResolveKernelPath();
        if (exe is null) return false;

        var geoDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "McloudClient", "geo");
        var logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "McloudClient", "logs");

        var args = new List<string>
        {
            "--managed",
            "--ipc-pipe", $@"\\.\pipe\{pipeName}",
            "--listen", "127.0.0.1:1080",
            "--log-dir", logDir,
        };
        var geoip = Path.Combine(geoDir, "geoip-cn.txt");
        var geosite = Path.Combine(geoDir, "geosite-cn.txt");
        if (File.Exists(geoip)) { args.Add("--geoip"); args.Add(geoip); }
        if (File.Exists(geosite)) { args.Add("--geosite"); args.Add(geosite); }

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            _kernel = Process.Start(psi);
            if (_kernel is null) return false;
            _owned = true;
            BindToJob(_kernel);
        }
        catch { return false; }

        // 等待管道就绪（最多 10s）
        for (var i = 0; i < 40; i++)
        {
            if (await IsKernelRunningAsync(pipeName)) return true;
            if (_kernel.HasExited) return false;
            await Task.Delay(250);
        }
        return false;
    }

    /// <summary>解析内核 exe：GUI 同目录（安装布局）优先，开发期回退到 target。</summary>
    private static string? ResolveKernelPath()
    {
        var guiDir = AppContext.BaseDirectory;
        var beside = Path.Combine(guiDir, "client-core.exe");
        if (File.Exists(beside)) return beside;

        // 开发期：gui/McloudClient/bin/x64/{Cfg}/net10.../win-x64/ → 仓库 target/{Cfg}/client-core.exe
        var dir = new DirectoryInfo(guiDir);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var target = Path.Combine(dir.FullName, "target", "debug", "client-core.exe");
            if (File.Exists(target)) return target;
            var rel = Path.Combine(dir.FullName, "target", "release", "client-core.exe");
            if (File.Exists(rel)) return rel;
        }
        return null;
    }

    private void BindToJob(Process proc)
    {
        _job = CreateJobObject(IntPtr.Zero, null);
        if (_job == IntPtr.Zero) return;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            },
        };
        var len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ptr, (uint)len);
            AssignProcessToJobObject(_job, proc.Handle);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public void Dispose()
    {
        // 关闭 Job 句柄触发 KILL_ON_JOB_CLOSE，仅终止本 GUI 拉起的内核。
        if (_job != IntPtr.Zero)
        {
            CloseHandle(_job);
            _job = IntPtr.Zero;
        }
        if (_owned && _kernel is { HasExited: false })
        {
            try { _kernel.Kill(); } catch { }
        }
        _kernel?.Dispose();
    }
}