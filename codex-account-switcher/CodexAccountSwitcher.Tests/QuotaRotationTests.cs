using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        CodexUsageResult.Succeeded(Window(left), Window(60), Now) with { AccountFingerprint = id, PlanName = "Plus" };

    [Fact]
    public void ClassifyOnlyFreshCompleteReadings()
    {
        var ok = Reading("alpha", 0.01);
        var zero = Reading("alpha", 0);
        Assert.False(QuotaRotation.AtOrBelowMinimum(ok, Now, 0));
        Assert.True(QuotaRotation.AtOrBelowMinimum(zero, Now, 0));
        Assert.True(QuotaRotation.AtOrBelowMinimum(ok with { Weekly = Window(0) }, Now, 0));
        Assert.True(QuotaRotation.AtOrBelowMinimum(ok with { FiveHour = null, Weekly = null, Monthly = Window(0) }, Now, 0));
        Assert.False(QuotaRotation.AtOrBelowMinimum(ok with { FiveHour = null, Weekly = null, Monthly = Window(50) }, Now, 0));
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
        Assert.All(unknown, r => Assert.Null(QuotaRotation.AtOrBelowMinimum(r, Now, 0)));
    }

    private static Dictionary<string, RotationReading> Sample() => new()
    {
        ["a"] = new(Reading("alpha", 0), "v1", true),
        ["b"] = new(Reading("beta", 30), "v2", true),
        ["c"] = new(Reading("gamma", 80), "v3", true)
    };

    [Theory]
    [InlineData("Free")]
    [InlineData(null)]
    [InlineData("future-tier")]
    public void RechecksBothSubscriptionsBeforeSwitchingEvenForExistingPools(string? planName)
    {
        var data = Sample();
        var policy = Policy with { MinimumPercent = 10 };
        var rotation = new QuotaRotation();
        RotationPlan? Pick() => rotation.Observe(policy, "a", "marker", data, true, Now);
        data["b"] = data["b"] with { Usage = Reading("beta", 90) with { PlanName = planName } };
        Assert.Equal("c", Pick()?.Target);
        data["a"] = data["a"] with { Usage = Reading("alpha", 0) with { PlanName = planName } };
        Assert.Null(Pick());
    }

    [Theory]
    [InlineData(10, 10, 10, 11, "c")]
    [InlineData(10, 9, 9.9, 10, null)]
    [InlineData(10, 10.01, 80, 90, null)]
    [InlineData(10, 9.9, 10.01, 99, "b")]
    [InlineData(0, 0, 0, 0.01, "c")]
    [InlineData(99, 99, 100, 100, "b")]
    public void ThresholdUsesRawPercentAcrossAllWindowsAndPreservesPoolOrder(
        int minimum, double source, double second, double third, string? expected)
    {
        var data = Sample();
        data["a"] = new(Reading("alpha", 100) with { Weekly = Window(source) }, "v1", true);
        data["b"] = new(Reading("beta", 100) with { Weekly = Window(100), Monthly = Window(second) }, "v2", true);
        data["c"] = new(Reading("gamma", third) with { Weekly = null }, "v3", true);
        var policy = Policy with { MinimumPercent = minimum };
        foreach (var running in new[] { true, false })
        {
            var result = new QuotaRotation().Observe(policy, "a", "marker", data, running, Now);
            Assert.Equal(expected, result?.Target);
        }
    }

    [Fact]
    public void ThresholdSkipsStaleUnknownAndOutOfPoolReadingsAndWrapsAround()
    {
        var policy = Policy with { MinimumPercent = 20 };
        var data = Sample();
        data["c"] = new(Reading("gamma", 20), "v3", true);
        data["other"] = new(Reading("outside", 95), "v4", true);
        var rotation = new QuotaRotation();
        RotationPlan? Pick(string name) => rotation.Observe(policy, name, "marker", data, true, Now);
        Assert.Equal("b", Pick("c")?.Target);
        data["b"] = new(Reading("beta", 90) with { FetchedAt = Now.AddMinutes(-2) }, "v2", true);
        Assert.Null(Pick("c"));
        data["b"] = new(Reading("beta", 90) with { Monthly = Window(null) }, "v2", true);
        Assert.Null(Pick("a"));
        data["a"] = new(Reading("alpha", 99), "v1", true);
        data["other"] = new(Reading("outside", 1), "v4", true);
        Assert.Null(Pick("other"));
        data["c"] = new(Reading("gamma", 0) with { Retryable = true }, "v3", true);
        Assert.Null(Pick("c"));
    }

    [Theory]
    [InlineData("first", "second", "b")]
    [InlineData("first", "first", "c")]
    [InlineData("first", null, "c")]
    [InlineData(null, "second", "c")]
    [InlineData(null, null, "c")]
    public void SharedWorkspaceRequiresDistinctMembersOnlyWhenSwitching(string? source, string? target, string expected)
    {
        var policy = new RotationPolicy(Guid.NewGuid(), [
            new("a", "workspace", source), new("b", "workspace", target), new("c", "outside")], 10);
        var data = Sample();
        data["a"] = new(Reading("workspace", 10), "first-auth", true, source);
        data["b"] = new(Reading("workspace", 55), "second-auth", true, target);
        data["c"] = new(Reading("outside", 95), "third-auth", true);
        RotationPlan? Pick() => new QuotaRotation().Observe(policy, "a", "marker", data, true, Now);
        Assert.Equal(expected, Pick()?.Target);
        data["b"] = data["b"] with { Version = "first-auth" };
        Assert.Equal("c", Pick()?.Target);
    }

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
    [InlineData("threshold-closed")]
    [InlineData("threshold-idle")]
    [InlineData("threshold-active")]
    [InlineData("threshold-busy-then-idle")]
    [InlineData("threshold-refused")]
    [InlineData("threshold-retry")]
    [InlineData("threshold-rollback")]
    [InlineData("threshold-changed-marker")]
    [InlineData("threshold-equal-target")]
    [InlineData("threshold-new-window")]
    [InlineData("threshold-failed-read")]
    [InlineData("threshold-manual-refresh")]
    [InlineData("subscription-only")]
    [InlineData("subscription-expired-login")]
    [InlineData("subscription-free")]
    [InlineData("subscription-unknown")]
    [InlineData("subscription-changed")]
    [InlineData("subscription-offline")]
    [InlineData("subscription-reauth")]
    [InlineData("subscription-duplicate")]
    [InlineData("workspace-distinct")]
    [InlineData("workspace-same-user")]
    [InlineData("workspace-replaced-target")]
    [InlineData("workspace-replaced-source")]
    [InlineData("workspace-renewed-token")]
    [InlineData("workspace-unknown-user")]
    public async Task IsolatedWorkerUsesOnlyConsentedAccountsAndRespectsDesktopState(string scenario)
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
            var chats = new RotationChats();
            var service = new AccountSwitcherService(layout, files, processes, database, chatSessions: chats, continueChats: () => true);
            var store = new ProfileCredentialStore(layout, files);
            var a = service.AddProfile("First").Name;
            var b = service.AddProfile("Second").Name;
            byte[] Login(string id) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                tokens = new { account_id = id, access_token = "fixture-only-" + id }
            });
            store.Write(a, Login("alpha"));
            store.Write(b, Login("beta"));
            if (scenario == "subscription-expired-login")
                store.Write(b, """{"tokens":{"account_id":"beta","access_token":"fixture.eyJleHAiOjF9.signature"}}"""u8);
            if (scenario == "subscription-duplicate") store.Write(b, Login("alpha"));
            File.WriteAllBytes(layout.AuthJsonPath, Login("alpha"));
            byte[] WorkspaceLogin(string? member, string token)
            {
                var claims = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
                {
                    ["https://api.openai.com/auth"] = new { chatgpt_user_id = member }
                });
                var encoded = Convert.ToBase64String(claims).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return JsonSerializer.SerializeToUtf8Bytes(new
                {
                    tokens = new { account_id = "alpha", access_token = token, id_token = $"test.{encoded}.fixture" }
                });
            }
            if (scenario.StartsWith("workspace-"))
            {
                var first = WorkspaceLogin("alice", "workspace-source");
                store.Write(a, first);
                File.WriteAllBytes(layout.AuthJsonPath, first);
                store.Write(b, WorkspaceLogin(scenario switch
                {
                    "workspace-same-user" => "alice", "workspace-unknown-user" => null, _ => "bob"
                }, "workspace-target"));
            }
            void Mark() => File.WriteAllText(layout.ActiveProfilePath,
                JsonSerializer.Serialize(new ActiveProfileState(a, DateTimeOffset.UtcNow)));
            Mark();
            var handler = new UsageHandler();
            if (scenario == "subscription-free") handler.TargetPlan = "free";
            if (scenario == "subscription-unknown") handler.TargetPlan = "unrecognized";
            using var http = new HttpClient(handler);
            var worker = new QuotaRotation();
            Task Poll() => UsageRefreshWorker.RefreshAsync(database, layout, service, files, http, default, worker);
            var server = new DesktopBridgeServer(database, files, processes, httpClientFactory: () => new HttpClient(handler, false));
            Task<DesktopBridgeResponse> Set(params string[] names) => server.HandleLineAsync(
                JsonSerializer.Serialize(new { id = "test", command = "setQuotaRotation", payload = new { names } }), default);

            Assert.Empty(RotationPolicy.Read(database, layout.CodexHome).Members);
            await Poll();
            Assert.Equal("preferences.rotationDuplicateProfile", (await Set(a, a)).Error);
            Assert.Equal("preferences.rotationMissingProfile", (await Set(a, "missing-profile")).Error);
            if (scenario.StartsWith("workspace-"))
            {
                var response = await server.HandleLineAsync(JsonSerializer.Serialize(new
                {
                    id = "workspace", command = "setQuotaRotation", payload = new { names = new[] { a, b }, minimumPercent = 10 }
                }), default);
                Assert.True(response.Ok, response.Error);
                var pool = RotationPolicy.Read(database, layout.CodexHome);
                Assert.Equal(new[] { a, b }, pool.Members.Select(m => m.Name));
                Assert.Equal(pool.Members[0].Fingerprint, pool.Members[1].Fingerprint);
                Assert.NotNull(pool.Members[0].OwnerKey);
                var stored = database.GetSetting(RotationPolicy.Key(layout.CodexHome));
                Assert.DoesNotContain("alice", stored);
                Assert.DoesNotContain("workspace-target", stored);
                processes.Running = false;
                if (scenario == "workspace-replaced-target") store.Write(b, WorkspaceLogin("carol", "workspace-target"));
                if (scenario == "workspace-replaced-source") File.WriteAllBytes(layout.AuthJsonPath, WorkspaceLogin("carol", "workspace-source"));
                if (scenario == "workspace-renewed-token") store.Write(b, WorkspaceLogin("bob", "workspace-target-renewed"));
                await UsageRefreshWorker.RefreshAsync(database, layout, service, files, http, default, new QuotaRotation(), poolOnly: true);
                var switchedUser = scenario is "workspace-distinct" or "workspace-renewed-token";
                Assert.Equal(switchedUser ? b : a, service.ReadActiveProfile());
                Assert.Equal(switchedUser ? 1 : 0, service.ListAuthBackups().Count);
                Assert.Equal(0, processes.Commands);
                return;
            }
            if (scenario.StartsWith("subscription-"))
            {
                Task<DesktopBridgeResponse> SavePool(params string[] names) => server.HandleLineAsync(
                    JsonSerializer.Serialize(new { id = "s", command = "setQuotaRotation",
                        payload = new { names, minimumPercent = 15 } }), default);
                Assert.True((await SavePool(a)).Ok);
                Assert.Equal(a, Assert.Single(RotationPolicy.Read(database, layout.CodexHome).Members).Name);
                if (scenario == "subscription-offline") handler.Offline = true;
                if (scenario == "subscription-reauth") handler.Unauthorized = true;
                if (scenario == "subscription-expired-login")
                    Assert.NotEqual(ProfileReadiness.Ready, service.ListProfiles().Single(p => p.Name == b).Readiness);
                await Poll();
                Assert.Equal(0, processes.Commands);
                if (scenario == "subscription-changed") store.Write(b, Login("replacement"));
                var response = await server.HandleLineAsync("""{"id":"l","command":"getLimits"}""", default);
                var limits = Assert.IsType<DesktopLimitDto[]>(response.Data);
                var eligible = scenario is not ("subscription-free" or "subscription-unknown" or "subscription-changed");
                Assert.Equal(eligible, limits.Single(x => x.Name == b).CanJoinRotation);
                var submission = await SavePool(a, b);
                Assert.Equal(eligible, submission.Ok);
                if (!eligible) Assert.Equal(scenario == "subscription-changed"
                    ? "preferences.rotationLoginChanged" : "preferences.rotationNoSubscription", submission.Error);
                Assert.Equal(eligible ? 2 : 1, RotationPolicy.Read(database, layout.CodexHome).Members.Length);
                if (scenario == "subscription-only") handler.TargetPlan = "free";
                await Poll();
                Assert.Equal(a, service.ReadActiveProfile());
                Assert.Equal(0, processes.Commands);
                if (scenario == "subscription-only") Assert.False((await SavePool(a, b)).Ok);
                return;
            }
            if (scenario.StartsWith("threshold-"))
            {
                Task<DesktopBridgeResponse> Save(object? minimumPercent) => server.HandleLineAsync(
                    JsonSerializer.Serialize(new { id = "test", command = "setQuotaRotation",
                        payload = new { names = new[] { a, b }, minimumPercent } }), default);
                foreach (var invalid in new object?[] { -1, 100, 1.5, "15", false, null })
                    Assert.False((await Save(invalid)).Ok);
                Assert.True((await Save(15)).Ok);
                Assert.False((await Save(101)).Ok);
                var settings = await server.HandleLineAsync("""{"id":"s","command":"getSettings"}""", default);
                var stored = JsonSerializer.SerializeToElement(settings.Data);
                Assert.Equal(15, stored.GetProperty("rotationMinimumPercent").GetInt32());
                Assert.False(stored.GetProperty("rotationLegacy").GetBoolean());
                handler.Left = 15;
                processes.Running = scenario is not ("threshold-closed" or "threshold-manual-refresh");
                chats.Idle = scenario is not ("threshold-active" or "threshold-busy-then-idle");
                processes.Refuse = scenario is "threshold-refused" or "threshold-retry";
                processes.FailLaunchOnce = scenario == "threshold-rollback";
                if (scenario == "threshold-new-window") chats.OnRead = () => processes.Generation++;
                if (scenario == "threshold-equal-target") handler.TargetLeft = 15;
                if (scenario == "threshold-failed-read") handler.Offline = true;
                if (scenario == "threshold-changed-marker") handler.DuringFetch = Mark;
                if (scenario == "threshold-manual-refresh")
                    Assert.True((await server.HandleLineAsync("""{"id":"r","command":"refreshLimits"}""", default)).Ok);
                else
                    await UsageRefreshWorker.RefreshAsync(database, layout, service, files, http, default, worker, poolOnly: true);
                if (scenario == "threshold-busy-then-idle")
                {
                    Assert.Equal(a, service.ReadActiveProfile());
                    Assert.Equal(0, processes.Commands);
                    chats.Idle = true;
                    await Poll();
                }
                if (scenario == "threshold-retry")
                {
                    var cooldownKey = RotationPolicy.Key(layout.CodexHome) + ".after";
                    var after = long.Parse(database.GetSetting(cooldownKey)!);
                    Assert.InRange(after - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 50L, 60L);
                    processes.Refuse = false;
                    await Poll();
                    Assert.Equal(a, service.ReadActiveProfile());
                    Assert.Equal(1, processes.Commands);
                    Assert.Contains(database.ListLogs(), row => row.Event == "rotation.retry");
                    database.SetSetting(cooldownKey, DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds().ToString());
                    handler.TargetLeft = 15;
                    await Poll();
                    Assert.Equal(a, service.ReadActiveProfile());
                    Assert.Equal(1, processes.Commands);
                    handler.TargetLeft = 16;
                    await Poll();
                    Assert.Equal("", database.GetSetting(cooldownKey));
                }
                var changed = scenario is "threshold-closed" or "threshold-idle" or "threshold-busy-then-idle"
                    or "threshold-manual-refresh" or "threshold-retry";
                Assert.Equal(changed ? b : a, service.ReadActiveProfile());
                Assert.Equal(Login(changed ? "beta" : "alpha"), File.ReadAllBytes(layout.AuthJsonPath));
                Assert.Equal(scenario switch
                {
                    "threshold-refused" => 1, "threshold-rollback" or "threshold-retry" => 3,
                    "threshold-idle" or "threshold-busy-then-idle" => 2, _ => 0
                }, processes.Commands);
                Assert.Equal(scenario is not ("threshold-closed" or "threshold-manual-refresh"), processes.Running);
                if (changed) Assert.True(Assert.Single(service.ListAuthBackups()).Valid);
                return;
            }
            var saved = await Set(a, b);
            Assert.True(saved.Ok, saved.Error);
            Assert.True(RotationPolicy.Read(database, layout.CodexHome).Legacy);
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

    [Theory]
    [InlineData("resume")]
    [InlineData("closed")]
    [InlineData("idle")]
    [InlineData("alreadyStarted")]
    [InlineData("completed")]
    [InlineData("paused")]
    [InlineData("approval")]
    [InlineData("unknown")]
    [InlineData("changed")]
    [InlineData("changedLogin")]
    [InlineData("declined")]
    [InlineData("lostReceipt")]
    [InlineData("off")]
    [InlineData("noTarget")]
    public async Task RotationRecoveryUsesOnlyConfirmedLiveTurns(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("nxt-resume-");
        try
        {
            var layout = CodexHomeLayout.FromHome(Path.Combine(root.FullName, ".codex"));
            Directory.CreateDirectory(layout.ProfilesDirectory);
            using (var index = new Microsoft.Data.Sqlite.SqliteConnection("Pooling=False;Data Source=" +
                Path.Combine(layout.CodexHome, "state_5.sqlite")))
            {
                index.Open();
                using var cmd = index.CreateCommand();
                cmd.CommandText = "CREATE TABLE threads(id,archived,updated_at); INSERT INTO threads VALUES('job',0,1)";
                cmd.ExecuteNonQuery();
            }
            var database = new SqliteAppDatabase(Path.Combine(root.FullName, "fixture.db"));
            database.SetSelectedCodexHome(layout.CodexHome);
            database.SetSetting("language", "zh");
            var files = new RealFileSystem();
            var processes = new Processes { Running = scenario != "closed", Refuse = scenario == "declined" };
            var client = new RotationClient(scenario, processes, layout);
            var chats = new ChatSessionService(layout, client, database: database);
            var service = new AccountSwitcherService(layout, files, processes, database, chatSessions: chats);
            var store = new ProfileCredentialStore(layout, files);
            var source = service.AddProfile("A").Name;
            var target = service.AddProfile("B").Name;
            byte[] Login(string id) => JsonSerializer.SerializeToUtf8Bytes(new
            {
                tokens = new { account_id = id, access_token = "fixture-only-" + id }
            });
            store.Write(source, Login("alpha"));
            store.Write(target, Login("beta"));
            File.WriteAllBytes(layout.AuthJsonPath, Login("alpha"));
            File.WriteAllText(layout.ActiveProfilePath, JsonSerializer.Serialize(new ActiveProfileState(source, Now)));
            var handler = new UsageHandler { Left = 1, TargetLeft = scenario == "noTarget" ? 1 : 2 };
            using var http = new HttpClient(handler);
            await UsageRefreshWorker.RefreshAsync(database, layout, service, files, http, default);
            var server = new DesktopBridgeServer(database, files, processes, () => new HttpClient(handler, false));
            var payload = JsonSerializer.SerializeToElement(new { names = new[] { source, target }, minimumPercent = 1,
                continueInterrupted = scenario != "off" });
            var request = new DesktopBridgeRequest("rotation", "setQuotaRotation", payload);
            Assert.False((await server.HandleCommandAsync(request, default, () => true)).Ok);
            var saved = await server.HandleCommandAsync(request, default);
            Assert.True(saved.Ok, saved.Error);
            var settings = await server.HandleLineAsync("""{"id":"s","command":"getSettings"}""", default);
            Assert.Equal(scenario != "off", JsonSerializer.SerializeToElement(settings.Data)
                .GetProperty("rotationContinueInterrupted").GetBoolean());
            Assert.False(JsonSerializer.SerializeToElement(settings.Data).GetProperty("continueActiveChats").GetBoolean());
            var rotation = new QuotaRotation();
            await UsageRefreshWorker.RefreshAsync(database, layout, service, files, http, default, rotation, true);
            var switched = scenario is "resume" or "closed" or "idle" or "alreadyStarted" or "completed"
                or "changedLogin" or "lostReceipt";
            Assert.Equal(switched ? target : source, service.ReadActiveProfile());
            Assert.Equal(scenario is "resume" or "lostReceipt" ? 1 : 0, client.Sends);
            Assert.Equal(scenario == "declined" ? 1 : switched && scenario != "closed" ? 2 : 0, processes.Commands);
            var logs = database.ListLogs();
            Assert.Contains(logs, l => l.Event == "rotation.check" && l.Result == "success");
            if (switched) Assert.Contains(logs, l => l.Event == "rotation.switch" && l.Result == "success");
            if (scenario == "noTarget") Assert.Contains(logs, l => l.Event == "rotation.noTarget");
            if (scenario is "off" or "approval" or "unknown") Assert.Contains(logs, l => l.Event == "rotation.deferred");
            if (scenario is "resume" or "alreadyStarted")
                Assert.Contains(logs, l => l.Event == "rotation.continue" && l.Result == "success");
            if (scenario is "lostReceipt" or "changedLogin")
                Assert.Contains(logs, l => l.Event == "rotation.continue" && l.Result == "partial");
            if (scenario is "closed" or "idle" or "paused") Assert.Equal(0, client.Sends);
            if (scenario is "resume" or "lostReceipt")
            {
                var snapshot = chats.ReadSnapshot()!;
                Assert.Single(snapshot.Chats);
                await chats.ContinueAsync(snapshot, default);
                Assert.Equal(1, client.Sends);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }

    private sealed class RotationClient(string scenario, Processes processes, CodexHomeLayout layout) : ICodexAppToolsClient
    {
        private int _scans;
        public int Sends;
        public Task<JsonObject> CallAsync(string caller, string tool, JsonObject args, CancellationToken token)
        {
            Assert.Equal("job", caller);
            var launched = processes.Commands >= 2;
            if (tool == "list_threads")
            {
                _scans++;
                var status = scenario switch { "idle" => "idle", "unknown" => "unknown", _ => "active" };
                return Task.FromResult(JsonSerializer.SerializeToNode(new { threads = new[] {
                    new { id = "job", hostId = "local", kind = "codex", status },
                    new { id = "old-pause", hostId = "local", kind = "codex", status = "notLoaded" }
                } })!.AsObject());
            }
            if (tool == "read_thread")
            {
                if (launched && scenario == "changedLogin") File.WriteAllText(layout.AuthJsonPath, "{}");
                var id = scenario == "changed" && _scans == 2 || scenario == "alreadyStarted" && launched ? "new" : "old";
                var type = launched && scenario != "alreadyStarted" ? "idle" : "active";
                var status = type == "active" ? (scenario == "paused" ? "interrupted" : "inProgress") :
                    scenario == "completed" ? "completed" : "interrupted";
                return Task.FromResult(JsonSerializer.SerializeToNode(new {
                    thread = new { id = caller, status = new { type,
                        activeFlags = scenario == "approval" ? new[] { "waitingOnApproval" } : Array.Empty<string>() } },
                    turns = new[] { new { id, status } }
                })!.AsObject());
            }
            Assert.Equal("send_message_to_thread", tool);
            Assert.True(launched);
            Assert.Equal("job", args["threadId"]!.ToString());
            Assert.Contains("账号已自动轮换", args["prompt"]!.ToString());
            Sends++;
            if (scenario == "lostReceipt") throw new IOException("fixture");
            return Task.FromResult(new JsonObject { ["threadId"] = caller });
        }
    }

    private sealed class RotationChats : IChatSessionService
    {
        public bool Idle;
        public Action? OnRead;
        public Task<bool> IsIdleForRotationAsync(CancellationToken token)
        {
            OnRead?.Invoke();
            return Task.FromResult(Idle);
        }
        public Task<ChatSessionSnapshot> CaptureAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<ChatContinuationOutcome> ContinueAsync(ChatSessionSnapshot snapshot, CancellationToken token)
            => throw new NotSupportedException();
    }

    private sealed class Processes : ICodexProcessService, IRotationProcessService
    {
        public bool Running = true;
        public bool Refuse, FailLaunchOnce;
        public int Generation = 1;
        public int Commands;
        public string? GetInstalledDesktopVersion() => "26.1000.1.0";
        public CodexDesktopInstance? FindRotationDesktop() => Running ? new(Generation, Now.UtcDateTime) : null;
        public Task<bool> TryCloseForRotationAsync(CodexDesktopInstance desktop, TimeSpan timeout, CancellationToken token)
        {
            Commands++;
            Running = Refuse;
            return Task.FromResult(!Running);
        }
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() =>
            Running ? [new("Codex", 1, "fixture")] : [];
        public Task StopCodexAsync(TimeSpan timeout, CancellationToken token) { Commands++; return Task.CompletedTask; }
        public Task LaunchCodexAsync(CancellationToken token)
        {
            Commands++;
            if (FailLaunchOnce) { FailLaunchOnce = false; throw new IOException("fixture"); }
            Running = true;
            return Task.CompletedTask;
        }
    }

    private sealed class UsageHandler : HttpMessageHandler
    {
        public bool Offline;
        public bool Unauthorized;
        public string TargetPlan = "plus";
        public int Left, TargetLeft = 50;
        public Action? DuringFetch;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Offline) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            if (Unauthorized) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            var id = request.Headers.GetValues("ChatGPT-Account-Id").Single();
            var target = id != "alpha" || request.Headers.Authorization?.Parameter?.StartsWith("workspace-target") == true;
            if (id == "alpha") DuringFetch?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    plan_type = id == "alpha" ? "plus" : TargetPlan,
                    rate_limit = new
                    {
                        primary_window = new { used_percent = 100 - (target ? TargetLeft : Left),
                            limit_window_seconds = 18000, reset_at = Now.AddHours(2).ToUnixTimeSeconds() }
                    }
                }))
            });
        }
    }
}
