using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OfflineChatter.Core.Engine;
using Xunit;

namespace OfflineChatter.Core.Tests;

public sealed class ProcessLifecycleTests
{
    private static ProcessStartInfo Cmd(string script) => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c \"" + script + "\"")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = true,
    };

    private const string LongRunning = "ping -n 30 127.0.0.1 >nul";

    private static EngineProcess NewEngine(TempDir tmp, Func<CancellationToken, Task<HealthStatus>>? probe = null) =>
        new(tmp.Path)
        {
            StartupTimeout = TimeSpan.FromSeconds(20),
            PollInterval = TimeSpan.FromMilliseconds(50),
            HealthProbe = probe ?? (_ => Task.FromResult(HealthStatus.NotListening)),
        };

    private static bool WaitGone(int pid, int ms = 8000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) return true;
            }
            catch (ArgumentException) { return true; }
            Thread.Sleep(50);
        }
        return false;
    }

    [Fact]
    public void ProcessJob_Dispose_Kills_The_Child()
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c " + LongRunning)
            { UseShellExecute = false, CreateNoWindow = true })!;
        var job = new ProcessJob();
        if (!job.Attach(p))
        {
            // Win7 во вложенном Job: проверять нечего, запасной план — PID-файл
            p.Kill();
            return;
        }
        Assert.True(job.IsAssigned);
        Assert.False(p.HasExited);
        job.Dispose();
        Assert.True(p.WaitForExit(5000), "process must die when the job is closed");
        job.Dispose(); // повторный вызов безопасен
    }

    [Fact]
    public void ProcessJob_KillLeftover_Kills_Process_Named_In_The_Pid_File()
    {
        using var tmp = new TempDir();
        var exe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        using var p = Process.Start(new ProcessStartInfo(exe, "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        var pidFile = tmp.Combine("server.pid");
        var job = new ProcessJob(pidFile);
        job.WritePidFile(p, exe);
        Assert.True(File.Exists(pidFile));

        ProcessJob.KillLeftover(pidFile, "Test");

        Assert.False(File.Exists(pidFile));
        Assert.True(p.WaitForExit(5000));
    }

    [Fact]
    public async Task Cancel_During_Startup_Kills_The_Process_And_Leaves_State_Stopped()
    {
        using var tmp = new TempDir();
        using var engine = NewEngine(tmp);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(Cmd(LongRunning), cts.Token));

        Assert.Equal(ServerState.Stopped, engine.State);
        Assert.Null(engine.Pid);
        Assert.Null(engine.LastError);
    }

    [Fact]
    public async Task Startup_Timeout_Fails_With_The_Log_Tail_And_Kills_The_Process()
    {
        using var tmp = new TempDir();
        using var engine = NewEngine(tmp);
        engine.StartupTimeout = TimeSpan.FromSeconds(1.5);

        var outcome = await engine.RunAsync(Cmd("echo hello-tail & " + LongRunning), CancellationToken.None);

        Assert.Equal(StartOutcome.Failed, outcome);
        Assert.Equal(ServerState.Failed, engine.State);
        Assert.Contains("did not become ready", engine.LastError);
        Assert.Contains("hello-tail", engine.LastError);
        Assert.Null(engine.Pid);
    }

    [Fact]
    public async Task Process_Exit_During_Startup_Fails_With_Code_And_Tail()
    {
        using var tmp = new TempDir();
        using var engine = NewEngine(tmp);

        var outcome = await engine.RunAsync(Cmd("echo boom & exit 3"), CancellationToken.None);

        Assert.Equal(StartOutcome.Failed, outcome);
        Assert.Equal(ServerState.Failed, engine.State);
        Assert.Contains("exited with code 3", engine.LastError);
        Assert.Contains("boom", engine.LastError);
    }

    [Fact]
    public async Task Bind_Failure_Is_Reported_As_Port_In_Use_So_The_Caller_Can_Retry()
    {
        using var tmp = new TempDir();
        using var engine = NewEngine(tmp);

        var outcome = await engine.RunAsync(Cmd("echo couldn't bind HTTP server socket, hostname: 127.0.0.1, port: 1 & exit 1"), CancellationToken.None);

        Assert.Equal(StartOutcome.PortInUse, outcome);
        Assert.NotEqual(ServerState.Failed, engine.State);
    }

    [Fact]
    public async Task Ready_Server_Can_Be_Stopped_Repeatedly_Without_Blocking()
    {
        using var tmp = new TempDir();
        var calls = 0;
        using var engine = NewEngine(tmp, _ => Task.FromResult(++calls < 3 ? HealthStatus.Loading : HealthStatus.Ready));

        var outcome = await engine.RunAsync(Cmd(LongRunning), CancellationToken.None);

        Assert.Equal(StartOutcome.Started, outcome);
        Assert.Equal(ServerState.Ready, engine.State);
        var pid = engine.Pid;
        Assert.NotNull(pid);

        await engine.StopAsync();
        await engine.StopAsync();
        engine.Stop();

        Assert.Equal(ServerState.Stopped, engine.State);
        Assert.Null(engine.Pid);
        Assert.True(WaitGone(pid!.Value));
    }

    [Fact]
    public async Task Loading_State_Is_Reported_While_Health_Returns_503()
    {
        using var tmp = new TempDir();
        var seenLoading = false;
        var calls = 0;
        using var engine = NewEngine(tmp, _ => Task.FromResult(++calls < 4 ? HealthStatus.Loading : HealthStatus.Ready));
        engine.StateChanged += (_, _) => seenLoading |= engine.State == ServerState.Loading;

        await engine.RunAsync(Cmd(LongRunning), CancellationToken.None);

        Assert.True(seenLoading);
        Assert.Equal(ServerState.Ready, engine.State);
    }

    [Theory]
    [InlineData("main: couldn't bind HTTP server socket, hostname: 127.0.0.1, port: 8080", true)]
    [InlineData("bind: Only one usage of each socket address (protocol/network address/port) is normally permitted", true)]
    [InlineData("Address already in use", true)]
    [InlineData("error loading model: out of memory", false)]
    [InlineData("", false)]
    public void IsBindFailure_Recognizes_Port_Conflicts_In_The_Server_Log(string output, bool expected) =>
        Assert.Equal(expected, EngineProcess.IsBindFailure(output));

    [Fact]
    public async Task WaitUntilReady_Throws_On_Cancel_And_Reports_Timeout_And_Exit()
    {
        var never = new Func<CancellationToken, Task<HealthStatus>>(_ => Task.FromResult(HealthStatus.NotListening));
        var fast = TimeSpan.FromMilliseconds(10);

        Assert.Equal(WaitOutcome.TimedOut, await EngineProcess.WaitUntilReadyAsync(never, () => false, TimeSpan.FromMilliseconds(100), fast, null, CancellationToken.None));
        Assert.Equal(WaitOutcome.ProcessExited, await EngineProcess.WaitUntilReadyAsync(never, () => true, TimeSpan.FromSeconds(5), fast, null, CancellationToken.None));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EngineProcess.WaitUntilReadyAsync(never, () => false, TimeSpan.FromSeconds(5), fast, null, cts.Token));
    }

    [Fact]
    public async Task StdioTransport_Dispose_Kills_The_Server_Through_Its_Job()
    {
        using var tmp = new TempDir();
        var cfg = new OfflineChatter.Core.Mcp.McpServerConfig
        {
            Name = "sleeper",
            Command = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Args = new System.Collections.Generic.List<string> { "/c", LongRunning },
            Cwd = tmp.Path,
        };
        var transport = new OfflineChatter.Core.Mcp.StdioTransport(cfg) { GracePeriod = TimeSpan.FromMilliseconds(200) };
        await transport.StartAsync(CancellationToken.None);
        var pid = transport.ProcessId;
        Assert.NotNull(pid);

        transport.Dispose();

        Assert.True(WaitGone(pid!.Value), "MCP server must be killed when the transport is disposed");
    }
}
