using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Services;
using LabelPrintCounter.Windows.EventLog;

namespace LabelPrintCounter.Tests;

public sealed class PrintLogStartupTests
{
    [Fact]
    public void ConsentOnceAndNoLoop()
    {
        Assert.Equal(StartupRoute.RequestConsent, AdministratorStartup.Decide(false,false,false,true));
        Assert.Equal(StartupRoute.Elevated, AdministratorStartup.Decide(true,false,true,true));
        Assert.Equal(StartupRoute.Elevated, AdministratorStartup.Decide(true,false,false,true));
        Assert.Equal(StartupRoute.Cancelled, AdministratorStartup.Decide(false,false,true,true));
        Assert.Equal(StartupRoute.OtherAccount, AdministratorStartup.Decide(true,false,true,false));
        Assert.Equal(StartupRoute.Continue, AdministratorStartup.Decide(false,true,false,true));
    }

    [Fact]
    public void ArgumentsIncludeSpacesAndPortablePath()
    {
        var args = new[] { "--minimized", "--data-dir", @"D:\test 数据\with space\" };
        var start = AdministratorStartup.BuildRequest(@"D:\test app\app.exe", args, Guid.NewGuid(), "test");
        Assert.True(start.UseShellExecute);
        Assert.Equal("runas",start.Verb);
        Assert.Equal(args,start.ArgumentList.Take(3));
        Assert.Equal(5,start.ArgumentList.Count);
    }

    [Fact]
    public void RepairLegacyProfileAndPreserveCustomIds()
    {
        var s = new AppSettings { EventLogEnabled = false };
        s.EventLog.OperationalLogName = "custom";
        s.EventLog.ReadFailureLog = false;
        s.EventLog.CompletedEventIds = new() { 805, 9307 };
        s.EventLog.PausedEventIds = new() { 307 };
        s.EventLog.RenderingEventIds.Clear();
        s.EventLog.FailedEventIds.Clear();
        PrintLogPolicy.Apply(s);
        PrintLogPolicy.Apply(s);
        Assert.True(s.EventLogEnabled);
        var map = s.EventLog.Bindings;
        Assert.Equal(PrintLogEventRole.Completed, map[PrintLogPolicy.Operational][307]);
        Assert.Equal(PrintLogEventRole.Completed, map[PrintLogPolicy.Operational][9307]);
        Assert.Equal(PrintLogEventRole.Rendering, map[PrintLogPolicy.Operational][805]);
        Assert.Equal(PrintLogEventRole.Failed, map[PrintLogPolicy.Admin][372]);
        Assert.Equal(2,s.EventLog.CompletedEventIds.Count);
    }

    private sealed class Probe : IPrintEventLogSource
    {
        public int Attempts;
        public bool Stuck, Reject, Throw;
        public EventLogHealth Log = new() { LogName = PrintLogPolicy.Operational, Accessible = true, Exists = true, IsAdministrator = true };
        public Task<IReadOnlyList<EventLogHealth>> GetHealthAsync(EventLogProfile profile, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Throw) throw new InvalidOperationException("test");
            return Task.FromResult<IReadOnlyList<EventLogHealth>>(new[] { Log });
        }
        public Task<EventLogEnableResult> TryEnableOperationalLogAsync(EventLogProfile profile, CancellationToken token)
        {
            Attempts++;
            if (!Stuck && !Reject) Log.Enabled = true;
            return Task.FromResult(new EventLogEnableResult { Success = !Reject, Message = Reject ? "拒绝" : "模拟" });
        }
        public Task<EventLogReadResult> ReadAsync(EventLogReadRequest request, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<EventLogEnableResult> Check() =>
            PrintLogPolicy.EnsureAsync(this, new EventLogProfile(), default);
    }

    [Fact]
    public async Task DisabledChannelIsEnabledAndReadBackOnlyOnce()
    {
        var p = new Probe();
        Assert.True((await p.Check()).Success);
        Assert.True((await p.Check()).Success);
        Assert.Equal(1,p.Attempts);
    }

    [Fact]
    public async Task EnableSuccessWithoutReadbackIsFailure()
    {
        var p = new Probe { Stuck = true };
        Assert.False((await p.Check()).Success);
        p.Log.Enabled = true;
        p.Log.ReadError = "权限受限";
        Assert.False((await p.Check()).Success);
        Assert.Equal(1,p.Attempts);
    }

    [Fact]
    public async Task DeniedOrMissingDoesNotPretendReady()
    {
        var p = new Probe { Reject = true };
        Assert.False((await p.Check()).Success);
        p.Log.IsAdministrator = false;
        Assert.False((await p.Check()).Success);
        p.Log.Exists = false;
        Assert.False((await p.Check()).Success);
        p.Throw = true;
        Assert.False((await p.Check()).Success);
        Assert.Equal(1,p.Attempts);
    }

    [Fact]
    public async Task NeverEnableNonPrintChannel()
    {
        var p = new Probe();
        var result = await PrintLogPolicy.EnsureAsync(p, new EventLogProfile { OperationalLogName = "Other" }, default);
        Assert.False(result.Success);
        Assert.Equal(0,p.Attempts);
    }

    [Fact]
    public async Task RestartBetween805And307KeepsCopiesAndSingleRow()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db, s => s.EventLogEnabled = true);
        await h.StartAsync();
        var time = h.Clock.UtcNow.AddSeconds(1);
        h.EventLog.Batches.Enqueue(new[]
        {
            new PrintLogEvent { LogName = PrintLogPolicy.Operational, RecordId = 777, EventId = 805,
                JobId = 37, Copies = 20000, PrinterName = "",
                Role = PrintLogEventRole.Rendering, TimeCreatedUtc = time }
        });
        await h.CycleAsync();
        Assert.Equal(1, h.Service.GetHealthSnapshot().RenderingLogCount);
        var restarted = new EngineHarness(db,s => s.EventLogEnabled = true,startUtc:h.Clock.UtcNow.AddSeconds(2));
        await restarted.StartAsync();
        var complete = TestData.CompletedEvent(time.AddSeconds(4),37,TestData.PrinterName,"A","tester",1,778);
        restarted.EventLog.Batches.Enqueue(new[] { complete });
        await restarted.CycleAsync();
        Assert.Equal(777,restarted.EventLog.LastRequest!.Watermarks[PrintLogPolicy.Operational].LastRecordId);
        Assert.Equal(1,restarted.Service.GetHealthSnapshot().CompletedLogCount);
        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Limit = 10 },default));
        Assert.Equal(20000,job.RegisteredQuantity);
        Assert.Equal(20000,job.Copies);
    }

    [Fact]
    public async Task IdlePollingDoesNotRewriteWatermarks()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db, s => s.EventLogEnabled = true);
        await h.StartAsync();
        await h.CycleAsync();
        var first = await db.SettingsRepo.GetAsync(SettingsKeys.EventLogWatermarks,default);
        Assert.NotNull(first);
        for (var i = 0; i < 120; i++) await h.CycleAsync();
        Assert.Equal(first,await db.SettingsRepo.GetAsync(SettingsKeys.EventLogWatermarks,default));
        var health = h.Service.GetHealthSnapshot();
        Assert.Equal(h.Clock.UtcNow,health.LastOperationalReadUtc);
        Assert.Equal(0,health.CompletedLogCount);
    }

    [Fact]
    public async Task ReadFailureAndRecoveryDistinguishLastSuccessFromAttempt()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db, s => s.EventLogEnabled = true);
        await h.StartAsync();
        await h.CycleAsync();
        var ok = h.Clock.UtcNow;
        h.EventLog.ReadThrows = true;
        await h.CycleAsync();
        var health = h.Service.GetHealthSnapshot();
        Assert.Equal(ok,health.LastOperationalReadUtc);
        Assert.Equal(h.Clock.UtcNow,health.LastEventLogPollAtUtc);
        Assert.Contains(health.Issues,x=>x.Code == "eventlog.read_failed");
        h.EventLog.ReadThrows = false;
        await h.CycleAsync();
        Assert.Equal(h.Clock.UtcNow,h.Service.GetHealthSnapshot().LastOperationalReadUtc);
    }

    [Fact]
    public void Positional805UsesEighthFieldNotGdiBytes()
    {
        var e = new PrintLogEvent { EventId = 805 };
        string?[] values = { null, "14", "17340", "2", "1", "300", "300", "1", "12000", "1" };
        PrintServiceEventLogSource.ApplyRendering(e, _ => null, i => values[i]);
        Assert.Equal(14,e.JobId);
        Assert.Equal(12000,e.Copies);
        Assert.Empty(e.PrinterName);
        values[8] = null;
        PrintServiceEventLogSource.ApplyRendering(e, _ => null, i => values[i]);
        Assert.Null(e.Copies);
        PrintServiceEventLogSource.ApplyRendering(e, key => key == "Copies" ? "32767" : null, i => values[i]);
        Assert.Equal(32767,e.Copies);
        PrintServiceEventLogSource.ApplyRendering(e, key => key == "Copies" ? "-15536" : null, i => values[i]);
        Assert.Null(e.Copies);
    }

    [Fact]
    public async Task LocalReadOnlyProbeWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("LPC_TEST_READ_LOGS") != "1") return;
        var source = new PrintServiceEventLogSource();
        var profile = new EventLogProfile();
        var logs = await source.GetHealthAsync(profile, default);
        var now = DateTime.UtcNow;
        var read = await source.ReadAsync(new EventLogReadRequest
            { Profile = profile, InitialStartUtc = now, CycleTimeUtc = now, MaxEvents = 10 }, default);
        foreach (var name in new[] { profile.OperationalLogName, profile.FailureLogName })
        {
            var health = Assert.Single(logs, x => x.LogName == name);
            var actual = Assert.Single(read.Logs, x => x.LogName == name);
            Console.WriteLine($"PRINT-PROBE {name} enabled={health.Enabled} probe={PrintLogPolicy.Readable(health)} query={read.Watermarks.ContainsKey(name)}");
            Assert.True(PrintLogPolicy.Readable(health), health.Message);
            Assert.True(PrintLogPolicy.Readable(actual), actual.Message);
            Assert.True(read.Watermarks.ContainsKey(name));
        }
    }

    [Fact]
    public async Task Delayed307KeptOnceWithoutAddingToManualQuantity()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db,s => s.EventLogEnabled = true);
        await h.StartAsync();
        await h.CycleAsync(TestData.Collection(TestData.Printer(jobs: TestData.Job(21,"A",3,3))));
        await h.CycleAsync(TestData.Collection(TestData.Printer()));
        var current = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Limit = 10 }, default));
        current.QuantitySource = QuantitySource.Manual;
        current.RegisteredQuantity = 17;
        await db.Jobs.UpdateAsync(current, default);
        var evidence = TestData.CompletedEvent(h.Clock.UtcNow,21,TestData.PrinterName,"A","tester",3,7801);
        for (var retry = 0; retry < 2; retry++)
        {
            h.EventLog.Batches.Enqueue(new[] { evidence });
            await h.CycleAsync();
        }
        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Limit = 10 }, default));
        Assert.Equal(17, job.RegisteredQuantity);
        var events = await db.Events.GetByJobAsync(job.Id,default);
        var saved = Assert.Single(events,e=>e.Source==EventSource.EventLog && e.EventType==PrintEventType.Completed);
        Assert.Equal(3,saved.Pages);
    }

    [Fact]
    public async Task FailedCheckpointReplaysFromLastSavedRecord()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db,s => s.EventLogEnabled = true);
        await h.StartAsync();
        await h.CycleAsync();
        using var c = db.Factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TRIGGER reject_progress BEFORE UPDATE ON settings
            WHEN NEW.key = 'eventlog.watermarks'
            BEGIN SELECT RAISE(FAIL,'checkpoint blocked'); END;
            """;
        cmd.ExecuteNonQuery();
        var ev = TestData.CompletedEvent(h.Clock.UtcNow,25,TestData.PrinterName,"B","tester",4,7901);
        h.EventLog.Batches.Enqueue(new[] { ev });
        await h.CycleAsync();
        Assert.Contains(h.Service.GetHealthSnapshot().Issues,x=>x.Code=="eventlog.read_failed");
        Assert.Null(h.Service.GetHealthSnapshot().LastEventConsumedAtUtc);
        cmd.CommandText = "DROP TRIGGER reject_progress;";
        cmd.ExecuteNonQuery();
        h.EventLog.Batches.Enqueue(new[] { ev });
        await h.CycleAsync();
        Assert.Equal(0,h.EventLog.LastRequest!.Watermarks[PrintLogPolicy.Operational].LastRecordId);
        Assert.Equal(1,h.Service.GetHealthSnapshot().CompletedLogCount);
        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { Limit = 10 },default));
        Assert.Equal(4,job.RegisteredQuantity);
        Assert.Single(await db.Events.GetByJobAsync(job.Id,default), x => x.Source == EventSource.EventLog);
    }
}
