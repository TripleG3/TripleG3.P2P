using System.Collections;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Microsoft.Data.SqlClient;
using TripleG3.P2P.Hubs;
using TripleG3.P2P.SqlServer;
using Xunit;

public sealed class SqlServerHostAuthorityProcessTests : IAsyncLifetime
{
    private const string WorkerEnvironment = "P2P_LEASE_TEST_PIPE";
    private static readonly bool IsWorker = Environment.GetEnvironmentVariable(WorkerEnvironment) is not null;
    private const string Master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private readonly string database = "P2P_Process_Test_" + Guid.NewGuid().ToString("N");
    private readonly Guid hub = Guid.NewGuid();
    private readonly List<Worker> workers = [];
    private bool created;
    private string ConnectionString => $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10";
    private SqlServerHostAuthority Authority(int seconds = 30) => new(ConnectionString, TimeSpan.FromSeconds(seconds), 10);

    public async Task InitializeAsync()
    {
        // The worker is an independently launched test host; it must not create its own database.
        if (Environment.GetEnvironmentVariable(WorkerEnvironment) is not null) return;
        await using var connection = new SqlConnection(Master);
        await connection.OpenAsync();
        await using (var command = new SqlCommand($"CREATE DATABASE [{database}]", connection) { CommandTimeout = 30 })
            await command.ExecuteNonQueryAsync();
        created = true;
        try
        {
            await using var target = new SqlConnection(ConnectionString);
            await target.OpenAsync();
            string schema = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "LeaseSchema.sql"));
            foreach (string batch in schema.Replace("\r\n", "\n").Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries))
            {
                await using var command = new SqlCommand(batch, target) { CommandTimeout = 10 };
                await command.ExecuteNonQueryAsync();
            }
            await using var setup = new SqlCommand("CREATE TABLE dbo.Work (Value int NOT NULL)", target) { CommandTimeout = 10 };
            await setup.ExecuteNonQueryAsync();
        }
        catch
        {
            await DropDatabaseAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        try
        {
            await Task.WhenAll(workers.Select(worker => worker.DisposeAsync().AsTask()));
        }
        finally
        {
            await DropDatabaseAsync();
        }
    }

    private async Task DropDatabaseAsync()
    {
        if (!created) return;
        await using var connection = new SqlConnection(Master);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];", connection) { CommandTimeout = 30 };
        await command.ExecuteNonQueryAsync();
        created = false;
    }

    [WindowsFact]
    public async Task CrashedOwnerExpiresAndReplacementFencesOldCredentialAndOwner()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var oldWorker = await StartWorkerAsync(20, deadline.Token);
        var old = await oldWorker.AcquireAsync(deadline.Token);
        Assert.NotNull(old);
        Assert.Equal(1, old.Host.Epoch);
        await oldWorker.DisposeAsync(); // Kill the complete test-host tree, without releasing its lease.
        var authority = Authority();
        Assert.Equal(old.Host, await authority.ReadAsync(hub, deadline.Token));
        Assert.Null(await authority.TryAcquireAsync(hub, Guid.NewGuid(), deadline.Token));
        while (await authority.ReadAsync(hub, deadline.Token) is not null)
            await Task.Delay(250, deadline.Token);

        var replacementWorker = await StartWorkerAsync(30, deadline.Token);
        var current = await replacementWorker.AcquireAsync(deadline.Token);
        Assert.NotNull(current);
        Assert.Equal(old.Host.Epoch + 1, current.Host.Epoch);
        Assert.NotEqual(old.Host.DeviceId, current.Host.DeviceId);
        Assert.False(await authority.RenewAsync(old, deadline.Token));
        await authority.ReleaseAsync(old, deadline.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.ExecuteFencedAsync(old, InsertAsync, deadline.Token));
        var staleCredential = current with { Credential = old.Credential };
        Assert.False(await authority.RenewAsync(staleCredential, deadline.Token));
        await authority.ReleaseAsync(staleCredential, deadline.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.ExecuteFencedAsync(staleCredential, InsertAsync, deadline.Token));
        Assert.Equal(current.Host, await authority.ReadAsync(hub, deadline.Token));
        Assert.Equal(1, await authority.ExecuteFencedAsync(current, InsertAsync, deadline.Token));
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(deadline.Token);
        await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.Work", connection) { CommandTimeout = 10 };
        Assert.Equal(1, (int)(await count.ExecuteScalarAsync(deadline.Token))!);
    }

    [WindowsFact]
    public async Task IndependentProcessesElectOnlyOneOwner()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var authority = Authority();
        var seed = await authority.TryAcquireAsync(hub, Guid.NewGuid(), deadline.Token);
        Assert.NotNull(seed);
        await authority.ReleaseAsync(seed, deadline.Token);
        var first = await StartWorkerAsync(30, deadline.Token);
        var second = await StartWorkerAsync(30, deadline.Token);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(deadline.Token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(deadline.Token);
        await using (var hold = new SqlCommand("SELECT Epoch FROM p2p.HostLease WITH (UPDLOCK, HOLDLOCK) WHERE HubId=@hub", connection, transaction) { CommandTimeout = 10 })
        {
            hold.Parameters.AddWithValue("@hub", hub);
            Assert.NotNull(await hold.ExecuteScalarAsync(deadline.Token));
        }
        int blocker;
        await using (var spid = new SqlCommand("SELECT @@SPID", connection, transaction) { CommandTimeout = 10 })
            blocker = Convert.ToInt32(await spid.ExecuteScalarAsync(deadline.Token));
        Task<ConnectedDeviceHostLease?> firstClaim = first.AcquireAsync(deadline.Token);
        Task<ConnectedDeviceHostLease?> secondClaim = second.AcquireAsync(deadline.Token);
        await using var observer = new SqlConnection(ConnectionString);
        await observer.OpenAsync(deadline.Token);
        using var waitForBlocked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        waitForBlocked.CancelAfter(TimeSpan.FromSeconds(7));
        int blocked;
        do
        {
            await using var query = new SqlCommand("WITH waiting AS (SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id=@blocker AND database_id=DB_ID() UNION ALL SELECT r.session_id FROM sys.dm_exec_requests r JOIN waiting w ON r.blocking_session_id=w.session_id WHERE r.database_id=DB_ID()) SELECT COUNT(DISTINCT s.program_name) FROM waiting w JOIN sys.dm_exec_sessions s ON s.session_id=w.session_id WHERE s.program_name IN (@first, @second)", observer) { CommandTimeout = 5 };
            query.Parameters.AddWithValue("@blocker", blocker);
            query.Parameters.AddWithValue("@first", first.ApplicationName);
            query.Parameters.AddWithValue("@second", second.ApplicationName);
            blocked = (int)(await query.ExecuteScalarAsync(waitForBlocked.Token))!;
            if (blocked < 2) await Task.Delay(50, waitForBlocked.Token);
        } while (blocked < 2);
        Assert.False(firstClaim.IsCompleted);
        Assert.False(secondClaim.IsCompleted);
        await transaction.CommitAsync(deadline.Token);
        var results = await Task.WhenAll(firstClaim, secondClaim);
        var winner = Assert.Single(results, result => result is not null)!;
        Assert.Equal(2, winner.Host.Epoch);
        Assert.Equal(winner.Host, await authority.ReadAsync(hub, deadline.Token));
        Assert.Null(await authority.TryAcquireAsync(hub, Guid.NewGuid(), deadline.Token));
    }

    private static async Task<int> InsertAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("INSERT dbo.Work VALUES (1)", connection, transaction) { CommandTimeout = 10 };
        await command.ExecuteNonQueryAsync(cancellationToken);
        return 1;
    }

    private async Task<Worker> StartWorkerAsync(int seconds, CancellationToken cancellationToken)
    {
        var worker = new Worker();
        workers.Add(worker);
        await worker.StartAsync(database, hub, seconds, cancellationToken);
        return worker;
    }

    // Invoked only by a separate dotnet vstest process. The inherited environment carries no credential.
    [WorkerFact]
    public async Task ProcessWorker()
    {
        string pipeName = Environment.GetEnvironmentVariable(WorkerEnvironment)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(deadline.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var request = JsonSerializer.Deserialize<Request>((await reader.ReadLineAsync(deadline.Token))!)!;
        string connection = $"Server=(localdb)\\MSSQLLocalDB;Database={request.Database};Integrated Security=true;Encrypt=false;Pooling=false;Connect Timeout=10;Application Name={request.ApplicationName}";
        var authority = new SqlServerHostAuthority(connection, TimeSpan.FromSeconds(request.Seconds), 10);
        await writer.WriteLineAsync("ready");
        if (await reader.ReadLineAsync(deadline.Token) != "acquire") throw new InvalidOperationException("Invalid worker command.");
        var lease = await authority.TryAcquireAsync(request.Hub, Guid.NewGuid(), deadline.Token);
        await writer.WriteLineAsync(JsonSerializer.Serialize(lease is null ? null : new Claim(lease.Host.HubId, lease.Host.DeviceId, lease.Host.Epoch, lease.Credential)));
        // Parent kills this process, never releases the claim. Exit immediately if the pipe closes.
        await reader.ReadLineAsync(deadline.Token);
    }

    // LocalDB and the kill-on-close process job are Windows-only.
    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Requires Windows LocalDB and process jobs"; }
    }

    private sealed class WorkerFactAttribute : FactAttribute
    {
        public WorkerFactAttribute() { if (!IsWorker || !OperatingSystem.IsWindows()) Skip = "Internal Windows subprocess entry point"; }
    }

    private sealed record Request(string Database, Guid Hub, int Seconds, string ApplicationName);
    private sealed record Claim(Guid Hub, Guid Device, long Epoch, string Credential)
    {
        public ConnectedDeviceHostLease ToLease() => new(new(Hub, Device, Epoch), Credential, CancellationToken.None);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimitInformation info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr process, SafeFileHandle job, out bool result);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Startup;
        public IntPtr AttributeList;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute,
        IntPtr value, nuint size, IntPtr previousValue, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
        IntPtr environment, string? currentDirectory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static SafeFileHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); throw new InvalidOperationException("Unable to create worker cleanup job."); }
        var limits = new ExtendedLimitInformation { Basic = new BasicLimitInformation { LimitFlags = 0x2000 } };
        if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            job.Dispose();
            throw new InvalidOperationException("Unable to configure worker cleanup job.");
        }
        return job;
    }

    private static Process StartSuspendedWorker(SafeFileHandle job, string pipeName)
    {
        string runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        string dotnet = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", "..", "dotnet.exe"));
        if (!File.Exists(dotnet)) throw new InvalidOperationException("Unable to locate dotnet host for worker.");
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value) variables[key] = value;
        variables[WorkerEnvironment] = pipeName;
        string environmentBlock = string.Concat(variables.Select(pair => $"{pair.Key}={pair.Value}\0")) + "\0";
        IntPtr environment = Marshal.StringToHGlobalUni(environmentBlock);
        var startup = new StartupInfoEx { Startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfoEx>() } };
        var command = new StringBuilder($"\"{dotnet}\" vstest \"{typeof(SqlServerHostAuthorityProcessTests).Assembly.Location}\" /TestCaseFilter:FullyQualifiedName=SqlServerHostAuthorityProcessTests.ProcessWorker");
        ProcessInformation info = default;
        bool resumed = false;
        bool attributeInitialized = false;
        IntPtr jobValue = IntPtr.Zero;
        Process? result = null;
        try
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            if (size == 0) throw new InvalidOperationException("Unable to size worker startup attributes.");
            startup.AttributeList = Marshal.AllocHGlobal(checked((int)size));
            if (!InitializeProcThreadAttributeList(startup.AttributeList, 1, 0, ref size))
                throw new InvalidOperationException($"Unable to initialize worker startup attributes (Windows error {Marshal.GetLastWin32Error()}).");
            attributeInitialized = true;
            jobValue = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobValue, job.DangerousGetHandle());
            // PROC_THREAD_ATTRIBUTE_JOB_LIST assigns the launcher atomically during creation.
            if (!UpdateProcThreadAttribute(startup.AttributeList, 0, 0x0002000D, jobValue, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException($"Unable to configure atomic job assignment (Windows error {Marshal.GetLastWin32Error()}).");
            if (!CreateProcessW(dotnet, command, IntPtr.Zero, IntPtr.Zero, false, 0x08080404,
                environment, null, ref startup, out info))
                throw new InvalidOperationException($"Unable to create job-bound worker launcher (Windows error {Marshal.GetLastWin32Error()}).");
            result = Process.GetProcessById(checked((int)info.ProcessId));
            _ = result.Handle;
            if (ResumeThread(info.Thread) == uint.MaxValue)
                throw new InvalidOperationException($"Unable to resume worker launcher (Windows error {Marshal.GetLastWin32Error()}).");
            resumed = true;
            return result;
        }
        finally
        {
            if (!resumed && info.Process != IntPtr.Zero)
            {
                TerminateProcess(info.Process, 1);
                WaitForSingleObject(info.Process, 10000);
                result?.Dispose();
            }
            if (info.Thread != IntPtr.Zero) CloseHandle(info.Thread);
            if (info.Process != IntPtr.Zero) CloseHandle(info.Process);
            if (attributeInitialized) DeleteProcThreadAttributeList(startup.AttributeList);
            if (startup.AttributeList != IntPtr.Zero) Marshal.FreeHGlobal(startup.AttributeList);
            if (jobValue != IntPtr.Zero) Marshal.FreeHGlobal(jobValue);
            Marshal.FreeHGlobal(environment);
        }
    }

    private sealed class Worker : IAsyncDisposable
    {
        private readonly string pipeName = "P2P_Lease_" + Guid.NewGuid().ToString("N");
        public string ApplicationName => pipeName;
        private readonly NamedPipeServerStream pipe;
        private readonly StreamReader reader;
        private readonly StreamWriter writer;
        private Process? process;
        private Process? workerProcess;
        private SafeFileHandle? job;
        private bool disposed;

        public Worker()
        {
            pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            reader = new StreamReader(pipe, leaveOpen: true);
            writer = new StreamWriter(pipe, leaveOpen: true);
        }

        public async Task StartAsync(string database, Guid hub, int seconds, CancellationToken cancellationToken)
        {
            job = CreateKillOnCloseJob();
            process = StartSuspendedWorker(job, pipeName);
            using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task connected = pipe.WaitForConnectionAsync(connectCancellation.Token);
            Task exited = process.WaitForExitAsync(cancellationToken);
            if (await Task.WhenAny(connected, exited) == exited && !connected.IsCompletedSuccessfully)
            {
                // A just-connected client still needs its PID captured for cleanup.
                connectCancellation.Cancel();
                try { await connected; } catch (OperationCanceledException) { }
                if (!connected.IsCompletedSuccessfully)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new InvalidOperationException($"Worker launcher exited before pipe connection (exit code {process.ExitCode}).");
                }
            }
            await connected;
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
                throw new InvalidOperationException("Unable to identify worker pipe client.");
            workerProcess = Process.GetProcessById(checked((int)pid));
            // Keep an open handle for the exact pipe client, independent of launcher ancestry.
            _ = workerProcess.Handle;
            if (!IsProcessInJob(workerProcess.Handle, job, out bool contained) || !contained)
                throw new InvalidOperationException("Actual worker escaped its cleanup job.");
            writer.AutoFlush = true;
            await writer.WriteLineAsync(JsonSerializer.Serialize(new Request(database, hub, seconds, ApplicationName)).AsMemory(), cancellationToken);
            if (await reader.ReadLineAsync(cancellationToken) != "ready") throw new InvalidOperationException("Worker did not become ready.");
        }

        public async Task<ConnectedDeviceHostLease?> AcquireAsync(CancellationToken cancellationToken)
        {
            await writer.WriteLineAsync("acquire".AsMemory(), cancellationToken);
            string result = await reader.ReadLineAsync(cancellationToken) ?? throw new InvalidOperationException("Worker exited before returning its claim.");
            return JsonSerializer.Deserialize<Claim>(result)?.ToLease();
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                // Kill and drain the actual pipe client, not merely the dotnet launcher.
                if (workerProcess is not null && !workerProcess.HasExited)
                {
                    try { workerProcess.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (workerProcess.HasExited) { }
                }
            }
            finally
            {
                job?.Dispose();
                try
                {
                    if (workerProcess is not null)
                        await workerProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    if (process is not null)
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally
                {
                    workerProcess?.Dispose();
                    process?.Dispose();
                    writer.Dispose();
                    reader.Dispose();
                    pipe.Dispose();
                }
            }
        }
    }
}
