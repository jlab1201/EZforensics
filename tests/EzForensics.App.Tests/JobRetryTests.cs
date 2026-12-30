using System.IO;
using System.Text.Json.Nodes;
using EzForensics.App.Services;
using EzForensics.App.ViewModels;
using EzForensics.Core.Execution;
using EzForensics.Core.Settings;
using EzForensics.Core.Triage;
using FluentAssertions;

namespace EzForensics.App.Tests;

[Collection("WpfApp")]
public sealed class JobRetryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ezf-retry-" + Guid.NewGuid().ToString("N")[..8]);
    public JobRetryTests() { Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_NoRetry_job_offers_no_retry(bool noRetry)
    {
        var prev = AppServices.Current;
        AppServices.Current = new AppServices(new JsonSettingsStore(Path.Combine(_dir, "settings.json")), new AppSettings());
        try
        {
            var queue = AppServices.Current.Queue;
            var job = queue.Enqueue(new JobSpec("t", "", Array.Empty<string>(), _dir, "Scan", "X", InProcess: (_, _) => Task.CompletedTask, NoRetry: noRetry), _dir);
            await queue.WhenAllAsync();
            job.IsFinished.Should().BeTrue();
            var list = new JobListViewModel((_, _) => { });
            list.ShowJob(job);

            list.RetryCommand.CanExecute(null).Should().Be(!noRetry);
            new OtherJobItem(job).CanRetryJob.Should().Be(!noRetry);
            var planned = new PlannedJobItem(new PlannedJob(job.Spec, true, null!, false));
            planned.AttachJob(job);
            planned.CanRetryJob.Should().Be(!noRetry);

            // not through Spectre's tool: it waits for the UI thread, and in a full run the test that made the application has ended
            var number = list.Rows.Select(r => r.Job).ToList().IndexOf(job) + 1;
            (list.RetryProblem(new JsonObject { ["job"] = number }) == null).Should().Be(!noRetry);
        }
        finally { AppServices.Current = prev; }
    }
}
