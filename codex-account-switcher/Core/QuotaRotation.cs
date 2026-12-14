using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// Names are local profile IDs. Bind membership to an account too, so replacing a
// saved sign-in cannot silently enrol a different user in a background switch.
internal sealed record RotationMember(string Name, string Fingerprint);
internal sealed record RotationPolicy(Guid Revision, RotationMember[] Members)
{
    internal static string Key(string home) => "nxt.rotation." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(home).ToUpperInvariant())));

    internal static RotationPolicy Read(SqliteAppDatabase db, string home)
    {
        if (db.GetSetting(Key(home)) is { Length: > 0 } raw)
        {
            try
            {
                var value = JsonSerializer.Deserialize<RotationPolicy>(raw);
                if (value is { Revision: var id, Members.Length: >= 2 and <= 256 } && id != Guid.Empty &&
                    value.Members.All(m => m is not null && !string.IsNullOrWhiteSpace(m.Name) &&
                        !string.IsNullOrWhiteSpace(m.Fingerprint)) &&
                    value.Members.DistinctBy(m => m.Fingerprint).Count() == value.Members.Length &&
                    value.Members.DistinctBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Count() == value.Members.Length)
                    return value;
            }
            catch (JsonException) { /* A damaged local preference must never enable rotation. */ }
        }
        return new(Guid.Empty, []);
    }

    internal static void Save(SqliteAppDatabase db, CodexHomeLayout layout, AccountSwitcherService switcher,
        IFileSystem files, string[] names)
    {
        var key = Key(layout.CodexHome);
        if (names.Length == 0) { db.SetSetting(key, ""); return; }
        if (names.Length is < 2 or > 256 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException("preferences.rotationInvalid");

        var profiles = switcher.ListProfiles();
        var active = switcher.ReadActiveProfile();
        var credentials = new ProfileCredentialStore(layout, files);
        var cached = db.ReadLimits(layout.CodexHome, name =>
            names.Contains(name) && profiles.Any(p => p.Name == name && p.Readiness == ProfileReadiness.Ready)
                ? UsageRefreshWorker.ReadCredentialVersion(name, layout, active, credentials, files) : "");
        var members = new List<RotationMember>();
        foreach (var name in names)
        {
            if (!profiles.Any(p => p.Name == name && p.Readiness == ProfileReadiness.Ready) ||
                !cached.TryGetValue(name, out var data) || !data.Success || data.Retryable ||
                string.IsNullOrWhiteSpace(data.AccountFingerprint) ||
                members.Any(m => m.Fingerprint == data.AccountFingerprint))
                throw new ArgumentException("preferences.rotationInvalid");
            members.Add(new(name, data.AccountFingerprint));
        }
        db.SetSetting(key, JsonSerializer.Serialize(new RotationPolicy(Guid.NewGuid(), members.ToArray())));
    }
}

internal sealed record RotationReading(CodexUsageResult Usage, string Version, bool Ready);
internal sealed record RotationPlan(string Source, string Target, string SourceVersion, string TargetVersion, string Marker);

// Only the long-lived usage worker owns this state. A refresh request, process
// restart or server-side API call by itself cannot create an exit transition.
internal sealed class QuotaRotation
{
    private sealed record Observation(Guid Revision, string Active, string Marker, DateTimeOffset At);
    private Observation? _running;
    internal void Reset() => _running = null;

    internal static bool? Empty(CodexUsageResult r, DateTimeOffset now)
    {
        if (!r.Success || r.Retryable || r.HasUnrecognizedWindows ||
            string.IsNullOrWhiteSpace(r.AccountFingerprint) ||
            r.FetchedAt is not { } t || t > now || now - t > TimeSpan.FromSeconds(90))
            return null;
        var windows = new[] { r.FiveHour, r.Weekly, r.Monthly }.OfType<CodexUsageWindow>().ToArray();
        if (windows.Length == 0 || windows.Any(w =>
            w.PercentLeft is not (>= 0 and <= 100) || w.ResetAt is not { } reset || reset <= now))
            return null;
        return windows.Any(w => w.PercentLeft == 0);
    }

    internal RotationPlan? Observe(RotationPolicy policy, string active, string marker,
        IReadOnlyDictionary<string, RotationReading> fresh, bool running, DateTimeOffset now)
    {
        var previous = _running;
        Reset();
        var ring = policy.Members;
        var i = Array.FindIndex(ring, m => m.Name == active);
        if (i < 0 || !fresh.TryGetValue(active, out var current) ||
            current.Usage.AccountFingerprint != ring[i].Fingerprint || Empty(current.Usage, now) != true)
            return null;
        if (running)
        {
            _running = new(policy.Revision, active, marker, now);
            return null;
        }
        if (previous is null || previous.Revision != policy.Revision || previous.Active != active ||
            previous.Marker != marker || now < previous.At || now - previous.At > TimeSpan.FromMinutes(8))
            return null;
        for (var offset = 1; offset < ring.Length; ++offset)
        {
            var candidate = ring[(i + offset) % ring.Length];
            if (candidate.Fingerprint != current.Usage.AccountFingerprint &&
                fresh.TryGetValue(candidate.Name, out var next) && next.Ready &&
                next.Usage.AccountFingerprint == candidate.Fingerprint && Empty(next.Usage, now) == false)
                return new(active, candidate.Name, current.Version, next.Version, marker);
        }
        return null;
    }

    internal async Task AfterRefreshAsync(SqliteAppDatabase db, CodexHomeLayout layout,
        AccountSwitcherService switcher, IFileSystem files, string? active,
        IReadOnlyDictionary<string, RotationReading> fresh, CancellationToken token)
    {
        try
        {
            var home = layout.CodexHome;
            var policy = RotationPolicy.Read(db, home);
            if (active is null || policy.Members.Length == 0 || switcher.HasPendingProfileLogin() ||
                !string.Equals(db.GetSelectedCodexHome() ?? CodexHomeLocator.FindCodexHome(), home, StringComparison.OrdinalIgnoreCase) ||
                !files.FileExists(layout.AuthJsonPath) || !files.FileExists(layout.ActiveProfilePath))
            { Reset(); return; }

            var now = DateTimeOffset.UtcNow;
            var plan = Observe(policy, active, files.ReadAllText(layout.ActiveProfilePath), fresh, switcher.IsCodexRunning(), now);
            if (plan is null) return;
            var cooldown = RotationPolicy.Key(home) + ".after";
            if (long.TryParse(db.GetSetting(cooldown), out var until) && now.ToUnixTimeSeconds() < until) return;

            token.ThrowIfCancellationRequested();
            // Persist before the attempt so a failed write or restart cannot cause a loop.
            db.SetSetting(cooldown, now.AddMinutes(10).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            var result = await switcher.SwitchToAsync(plan.Target, token, null, plan);
            DiagnosticLogWorker.Record(db, OperationEvent.SwitchProfile,
                result.Success ? OperationResult.Success : OperationResult.Failed);
            if (result.Success) UsageRefreshWorker.RequestRefresh(db);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Reset();
            DiagnosticLogWorker.Record(db, OperationEvent.SwitchProfile, OperationResult.Failed);
        }
    }
}
