using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;
using LabelPrintCounter.Windows.Persistence;

namespace LabelPrintCounter.Tests;

public sealed class VolumeRegressionTests
{
    [Fact]
    public async Task Simulated50000Jobs_ReconcileAllGroupsAndHistory()
    {
        using var db = TestDatabase.Create();
        using var con = db.Factory.Open();
        using var command = con.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<50000)
            INSERT INTO print_jobs (job_key, printer_name, printer_name_norm, job_id, document_name,
                first_seen_utc, last_updated_utc, status, is_terminal, total_pages, registered_quantity)
            SELECT 'task-'||i,'P1','p1',i,'label-'||(i%50),
                '2026-12-17T02:00:00.0000000Z','2026-12-17T02:01:00.0000000Z','Completed',1,50000,50000 FROM n;
            """;
        command.CommandTimeout = 120;
        command.ExecuteNonQuery();
        var from = new DateTime(2026,12,17,0,0,0,DateTimeKind.Utc);
        var to = from.AddDays(1);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var summary = await db.Jobs.GetSummaryAsync(from,to,default);
        var categories = await db.Jobs.GetCategoryStatsAsync(from,to,default);
        var printers = await db.Jobs.GetPrinterStatsAsync(from,to,default);
        var labels = await db.Jobs.GetLabelStatsAsync(from,to,default,false);
        var elapsed = clock.ElapsedMilliseconds;
        clock.Restart();
        var jobs = await db.Jobs.QueryAsync(new JobQuery { Limit = 2000 }, default);
        Console.WriteLine($"50000 rows: summary + 3 groups {elapsed}ms, history {clock.ElapsedMilliseconds}ms");
        Assert.Equal(2000, jobs.Count);
        Assert.Equal(50000, summary.JobCount);
        Assert.Equal(2500000000L, summary.RegisteredQuantity);
        Assert.Equal(summary.RegisteredQuantity, summary.TotalPages);
        Assert.Equal(summary.RegisteredQuantity, Assert.Single(categories).RegisteredQuantity);
        Assert.Equal(summary.RegisteredQuantity, Assert.Single(printers).RegisteredQuantity);
        Assert.Equal(50, labels.Count);
        Assert.Equal(summary.RegisteredQuantity, labels.Sum(x => x.RegisteredQuantity));
    }

    [Fact]
    public async Task V2Migration_PreservesManualAndPersistsCopies()
    {
        using var db = TestDatabase.Create();
        var now = DateTime.UtcNow;
        long id = await db.Jobs.InsertAsync(new PrintJobRecord { JobKey = "old", PrinterName = "P",
            JobId = 2, FirstSeenUtc = now, LastUpdatedUtc = now, RegisteredQuantity = 17,
            QuantitySource = QuantitySource.Manual, QuantityConfidence = QuantityConfidence.Confirmed },default);
        using (var c = db.Factory.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                ALTER TABLE print_jobs DROP COLUMN copies;
                ALTER TABLE print_jobs DROP COLUMN template_expected_pages;
                PRAGMA user_version=2;
                """;
            cmd.ExecuteNonQuery();
        }
        DatabaseInitializer.Initialize(db.Factory);
        DatabaseInitializer.Initialize(db.Factory);
        var job = (await db.Jobs.GetByIdAsync(id, default))!;
        Assert.Equal(1, job.Copies);
        Assert.Equal(0, job.TemplateExpectedPages);
        Assert.Equal(17, job.RegisteredQuantity);
        Assert.Equal(QuantitySource.Manual, job.QuantitySource);
        job.Copies = 50000;
        job.TemplateExpectedPages = 2;
        await db.Jobs.UpdateAsync(job,default);
        job = (await db.Jobs.GetByIdAsync(id,default))!;
        Assert.Equal(50000,job.Copies);
        Assert.Equal(2,job.TemplateExpectedPages);
    }

    [Fact]
    public async Task BriefQueueGap_LeavesJobActive()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db);
        await h.StartAsync();
        var job = TestData.Job(2,"A",50000,20,submittedAtUtc:h.Clock.UtcNow);
        await h.CycleAsync(TestData.Collection(TestData.Printer(jobs: job)));
        h.Clock.Advance(TimeSpan.FromMilliseconds(80));
        h.Collector.Next = TestData.Collection(TestData.Printer());
        await h.Service.RunCycleAsync();
        Assert.True(h.Service.HasActiveJobs);
        job.PagesPrinted = 50000;
        await h.CycleAsync(TestData.Collection(TestData.Printer(jobs:job)));
        await h.CycleAsync(TestData.Collection(TestData.Printer()));
        var final = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 10 }, default));
        Assert.Equal(50000,final.RegisteredQuantity);
    }

    [Fact]
    public async Task Expanded307_CanRecord50000Pages()
    {
        using var db = TestDatabase.Create();
        var h = new EngineHarness(db, s => s.EventLogEnabled = true);
        await h.StartAsync();
        var time = h.Clock.UtcNow.AddSeconds(2);
        h.EventLog.Batches.Enqueue(new[]
        {
            new PrintLogEvent { LogName = "Microsoft-Windows-PrintService/Operational", EventId = 805,
                RecordId = 9901, TimeCreatedUtc = time.AddSeconds(-1), Role = PrintLogEventRole.Rendering,
                JobId = 701, Copies = 1, PrinterName = "" },
            TestData.CompletedEvent(time, 701, TestData.PrinterName, "A.xlsx", "tester", 50000, recordId: 9902)
        });
        await h.CycleAsync(TestData.Collection(TestData.Printer()));
        var job = Assert.Single(await db.Jobs.QueryAsync(new JobQuery { IncludeActive = true, Limit = 10 }, default));
        Assert.Equal(50000,job.RegisteredQuantity);
        Assert.Equal(1,job.Copies);
        Assert.True(job.NeedsReview);
    }
}