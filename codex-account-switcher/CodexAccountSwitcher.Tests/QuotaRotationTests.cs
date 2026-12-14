using System.Net;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Tests;

public sealed class QuotaRotationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly RotationPolicy Policy = new(Guid.NewGuid(),
        [new("a", "alpha"), new("b", "beta"), new("c", "gamma")]);
    private static CodexUsageWindow Window(double? left) => new(left, Now.AddHours(2));
    private static CodexUsageResult Reading(string id, double left) =>
        CodexUsageResult.Succeeded(Window(left), Window(60), Now) with { AccountFingerprint = id };

    [Fact]
    public void ClassifyOnlyFreshCompleteReadings()
    {
        var ok = Reading("alpha", 0.01);
        var zero = Reading("alpha", 0);
        Assert.False(QuotaRotation.Empty(ok, Now));
        Assert.True(QuotaRotation.Empty(zero, Now));
        Assert.True(QuotaRotation.Empty(ok with { Weekly = Window(0) }, Now));
        Assert.True(QuotaRotation.Empty(ok with { FiveHour = null, Weekly = null, Monthly = Window(0) }, Now));
        Assert.False(QuotaRotation.Empty(ok with { FiveHour = null, Weekly = null, Monthly = Window(50) }, Now));
        CodexUsageResult[] unknown =
        [
            zero with { FetchedAt = Now.AddSeconds(-91) }, zero with { FetchedAt = Now.AddSeconds(1) },
            zero with { FetchedAt = null }, zero with { AccountFingerprint = null },
            zero with { FiveHour = null, Weekly = null }, zero with { Weekly = Window(double.NaN) },
            zero with { Weekly = Window(null) }, zero with { FiveHour = Window(-1) }, zero with { Weekly = Window(101) },
            zero with { FiveHour = new(0, Now) }, zero with { Weekly = new(42, null) },
            zero with { Success = false }, zero with { Retryable = true }, zero with { HasUnrecognizedWindows = true },
            CodexUsageResult.Failed("HTTP 429")
        ];
        Assert.All(unknown, r => Assert.Null(QuotaRotation.Empty(r, Now)));
    }

    private static Dictionary<string, RotationReading> Sample() => new()
    {
        ["a"] = new(Reading("alpha", 0), "v1", true),
        ["b"] = new(Reading("beta", 30), "v2", true),
        ["c"] = new(Reading("gamma", 80), "v3", true)
    };

    [Theory]
    [InlineData("ok", "b")]
    [InlineData("not-ready", "c")]
    [InlineData("same-account", "c")]
    [InlineData("new-identity", "c")]
    [InlineData("retryable", "c")]
    [InlineData("removed", "c")]
    [InlineData("all-empty", null)]
    [InlineData("source-recovered", null)]
    [InlineData("source-changed", null)]
    [InlineData("still-running", null)]
    [InlineData("edited-policy", null)]
    [InlineData("manual-switch", null)]
    [InlineData("unobserved", null)]
    [InlineData("stale-exit", null)]
    public void RequiresOneRecentlyObservedExitAndChecksTheEntireRing(string scenario, string? expected)
    {
        var rotation = new QuotaRotation();
        var data = Sample();
        if (scenario != "unobserved")
            Assert.Null(rotation.Observe(Policy, "a", "start", data, true, Now));
        switch (scenario)
        {
            case "not-ready": data["b"] = data["b"] with { Ready = false }; break;
            case "same-account": data["b"] = new(Reading("alpha", 75), "v2", true); break;
            case "new-identity": data["b"] = new(Reading("other", 75), "v2", true); break;
            case "retryable": data["b"] = new(Reading("beta", 25) with { Retryable = true }, "v2", true); break;
            case "removed": data.Remove("b"); break;
            case "all-empty":
                data["b"] = new(Reading("beta", 0), "v2", true);
                data["c"] = new(Reading("gamma", 0), "v3", true);
                break;
            case "source-recovered": data["a"] = new(Reading("alpha", 10), "v1", true); break;
            case "source-changed": data["a"] = new(Reading("unknown", 0), "v1", true); break;
        }

        var policy = scenario == "edited-policy" ? Policy with { Revision = Guid.NewGuid() } : Policy;
        var at = scenario == "stale-exit" ? Now.AddMinutes(9) : Now;
        if (at != Now)
            foreach (var name in data.Keys.ToArray())
                data[name] = data[name] with { Usage = data[name].Usage with { FetchedAt = at } };
        var result = rotation.Observe(policy, "a", scenario == "manual-switch" ? "changed" : "start",
            data, scenario == "still-running", at);
        Assert.Equal(expected, result?.Target);
        if (scenario != "still-running") Assert.Null(rotation.Observe(Policy, "a", "start", Sample(), false, Now));
    }

    [Fact]
    public void TailWrapsToFirstSelectedProfile()
    {
        var data = Sample();
        data["c"] = new(Reading("gamma", 0), "v3", true);
        data["a"] = new(Reading("alpha", 10), "v1", true);
        var rotation = new QuotaRotation();
        Assert.Null(rotation.Observe(Policy, "c", "marker", data, true, Now));
        Assert.Equal("a", rotation.Observe(Policy, "c", "marker", data, false, Now)?.Target);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("stale-target")]
    [InlineData("disable")]
    [InlineData("cooldown")]
    [InlineData("changed-marker")]
    [InlineData("logout")]
    [InlineData("bad-network")]
    [InlineData("still-running")]
    public async Task IsolatedWorkerUsesOnlyConsentedAccountsAndNeverControlsProcesses(string scenario)
    {
        var root = Path.Combine(Path.GetTempPath(), "nxt-rotation-tests", Guid.NewGuid().ToString("N"));
        var layout = CodexHomeLayout.FromHome(Path.Combine(root, ".codex"));
        Directory.CreateDirectory(layout.ProfilesDirectory);
        try
        {
            var database = new SqliteAppDatabase(Path.Combine(root, "test.db"));
            database.SetSelectedCodexHome(layout.CodexHome);
            var files = new RealFileSystem();
            var processes = new Processes();
            var service = new AccountSwitcherService(layout, files, processes, database, continueChats: () => true);
            var store = new ProfileCredentialStore(layout, files);
            var a = service.AddProfile("First").Name;
            var b = service.AddProfile("Second").Name;
            byte[] Login(string id) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                tokens = new { account_id = id, access_token = "fixture-only-" + id }
            });
            store.Write(a, Login("alpha"));
            store.Write(b, Login("beta"));
            File.WriteAllBytes(layout.AuthJsonPath, Login("alpha"));
            void Mark() => File.WriteAllText(layout.ActiveProfilePath,
                JsonSerializer.Serialize(new ActiveProfileState(a, DateTimeOffset.UtcNow)));
            Mark();
            var handler = new UsageHandler();
            using var http = new HttpClient(handler);
            var worker = new QuotaRotation();
            Task Poll() => UsageRefreshWorker.RefreshAsync(database, layout, service, files, http, default, worker);
            var server = new DesktopBridgeServer(database, files, processes);
            Task<DesktopBridgeResponse> Set(params string[] names) => server.HandleLineAsync(
                JsonSerializer.Serialize(new { id = "test", command = "setQuotaRotation", payload = new { names } }), default);

            Assert.Empty(RotationPolicy.Read(database, layout.CodexHome).Members);
            await Poll();
            Assert.False((await Set(a, a)).Ok);
            var saved = await Set(a, b);
            Assert.True(saved.Ok, saved.Error);
            Assert.Equal(new[] { a, b }, RotationPolicy.Read(database, layout.CodexHome).Members.Select(m => m.Name));
            Assert.Empty(RotationPolicy.Read(database, root).Members);
            await Poll();
            Assert.Equal(a, service.ReadActiveProfile());
            processes.Running = scenario == "still-running";
            switch (scenario)
            {
                case "stale-target": store.Write(b, Login("other")); break;
                case "disable": Assert.True((await Set()).Ok); break;
                case "changed-marker": Mark(); break;
                case "logout": File.Delete(layout.AuthJsonPath); break;
                case "cooldown": database.SetSetting(RotationPolicy.Key(layout.CodexHome) + ".after",
                    DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString()); break;
                case "bad-network": handler.Offline = true; break;
            }
            await Poll();
            var switched = scenario == "success";
            Assert.Equal(switched ? b : a, service.ReadActiveProfile());
            if (scenario == "logout") Assert.False(File.Exists(layout.AuthJsonPath));
            else Assert.Equal(Login(switched ? "beta" : "alpha"), File.ReadAllBytes(layout.AuthJsonPath));
            Assert.Equal(0, processes.Commands);
            if (switched)
            {
                Assert.True(Assert.Single(service.ListAuthBackups()).Valid);
                await Poll();
                Assert.Equal(b, service.ReadActiveProfile());
                Assert.Single(service.ListAuthBackups());
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private sealed class Processes : ICodexProcessService
    {
        public bool Running = true;
        public int Commands;
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() =>
            Running ? [new("Codex", 1, "fixture")] : [];
        public Task StopCodexAsync(TimeSpan timeout, CancellationToken token) { Commands++; return Task.CompletedTask; }
        public Task LaunchCodexAsync(CancellationToken token) { Commands++; return Task.CompletedTask; }
    }

    private sealed class UsageHandler : HttpMessageHandler
    {
        public bool Offline;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Offline) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            var id = request.Headers.GetValues("ChatGPT-Account-Id").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    plan_type = "plus",
                    rate_limit = new
                    {
                        primary_window = new { used_percent = id == "alpha" ? 100 : 50,
                            limit_window_seconds = 18000, reset_at = Now.AddHours(2).ToUnixTimeSeconds() }
                    }
                }))
            });
        }
    }
}
