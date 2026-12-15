using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// A workspace account_id can be shared by several users. Profile names identify
// pool entries. Bind to the workspace and, when available, the individual owner.
internal sealed record RotationMember(string Name, string Fingerprint, string? OwnerKey = null)
{
    internal bool Matches(RotationReading reading) =>
        Fingerprint == reading.Usage.AccountFingerprint && (OwnerKey is null || OwnerKey == reading.OwnerKey);
}
internal sealed record RotationPolicy(Guid Revision, RotationMember[] Members, int? MinimumPercent = null,
    bool ContinueInterrupted = false)
{
    // Missing in 4.1.1. Never grant permission to restart an idle desktop on upgrade.
    internal const int DefaultMinimumPercent = 10;
    internal bool Legacy => MinimumPercent is null && Members.Length != 0;
    internal static string Key(string home) => "nxt.rotation." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(home).ToUpperInvariant())));

    internal static RotationPolicy Read(SqliteAppDatabase db, string home)
    {
        if (db.GetSetting(Key(home)) is { Length: > 0 } raw)
        {
            try
            {
                var value = JsonSerializer.Deserialize<RotationPolicy>(raw);
                if (value is { Revision: var id, Members.Length: >= 1 and <= 256 } && id != Guid.Empty &&
                    value.MinimumPercent is null or (>= 0 and <= 99) &&
                    value.Members.All(m => m is not null && !string.IsNullOrWhiteSpace(m.Name) &&
                        !string.IsNullOrWhiteSpace(m.Fingerprint)) &&
                    value.Members.DistinctBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Count() == value.Members.Length)
                    return value;
            }
            catch (JsonException) { /* A damaged local preference must never enable rotation. */ }
        }
        return new(Guid.Empty, [], DefaultMinimumPercent);
    }

    // Enrolment uses only the plan bound to this account. Credentials and fresh
    // quota windows are checked independently at the point of switching.
    internal static bool CanJoin(CodexUsageResult usage) =>
        !string.IsNullOrWhiteSpace(usage.AccountFingerprint) && CodexUsageService.IsSubscriptionPlan(usage.PlanName);

    internal static void Save(SqliteAppDatabase db, CodexHomeLayout layout, AccountSwitcherService switcher,
        IFileSystem files, string[] names, int? minimumPercent, bool continueInterrupted = false)
    {
        var key = Key(layout.CodexHome);
        if (names.Length == 0) { db.SetSetting(key, ""); return; }
        if (minimumPercent is < 0 or > 99)
            throw new ArgumentException("preferences.rotationRange");
        if (names.Length > 256)
            throw new ArgumentException("preferences.rotationInvalid");
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException("preferences.rotationDuplicateProfile");

        var profiles = switcher.ListProfiles().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (names.Any(name => !profiles.Contains(name))) throw new ArgumentException("preferences.rotationMissingProfile");
        var active = switcher.ReadActiveProfile();
        var credentials = new ProfileCredentialStore(layout, files);
        var bindings = names.ToDictionary(name => name, name =>
            UsageRefreshWorker.ReadRotationBinding(name, layout, active, credentials, files), StringComparer.OrdinalIgnoreCase);
        var cached = db.ReadLimits(layout.CodexHome, name =>
            bindings.TryGetValue(name, out var binding) ? binding.Version : "");
        var members = new List<RotationMember>();
        foreach (var name in names)
        {
            if (!cached.TryGetValue(name, out var data))
                throw new ArgumentException("preferences.rotationLoginChanged");
            if (!CanJoin(data)) throw new ArgumentException("preferences.rotationNoSubscription");
            members.Add(new(name, data.AccountFingerprint!, bindings[name].OwnerKey));
        }
        db.SetSetting(key, JsonSerializer.Serialize(new RotationPolicy(Guid.NewGuid(), members.ToArray(), minimumPercent,
            minimumPercent.HasValue && continueInterrupted)));
    }
}

internal sealed record RotationReading(CodexUsageResult Usage, string Version, bool Ready, string? OwnerKey = null)
{
    // Duplicate sign-ins may be saved. Skip them at switch time. Within one
    // workspace only two independently identified members can rotate.
    internal bool IsDifferentLogin(RotationReading other) =>
        Version != other.Version && (Usage.AccountFingerprint != other.Usage.AccountFingerprint ||
            OwnerKey is not null && other.OwnerKey is not null && OwnerKey != other.OwnerKey);
}
internal sealed record RotationPlan(string Source, string Target, string SourceVersion, string TargetVersion,
    string Marker, DateTimeOffset ValidUntil, CodexDesktopInstance? Desktop = null,
    ChatSessionSnapshot? Interrupted = null);

// Only 4.1.1 policies need the two observations spanning a natural exit.
internal sealed class QuotaRotation
{
    private sealed record Observation(Guid Revision, string Active, string Marker, DateTimeOffset At);
    private Observation? _running;
    internal void Reset() => _running = null;

    internal static bool? AtOrBelowMinimum(CodexUsageResult r, DateTimeOffset now, int minimumPercent)
    {
        if (!RotationPolicy.CanJoin(r) || !r.Success || r.Retryable || r.HasUnrecognizedWindows ||
            r.FetchedAt is not { } t || t > now || now - t > TimeSpan.FromSeconds(90))
            return null;
        var windows = new[] { r.FiveHour, r.Weekly, r.Monthly }.OfType<CodexUsageWindow>().ToArray();
        if (windows.Length == 0 || windows.Any(w =>
            w.PercentLeft is not (>= 0 and <= 100) || w.ResetAt is not { } reset || reset <= now))
            return null;
        return windows.Any(w => w.PercentLeft <= minimumPercent);
    }

    private static DateTimeOffset ValidUntil(CodexUsageResult r) =>
        new[] { r.FetchedAt!.Value.AddSeconds(90), r.FiveHour?.ResetAt, r.Weekly?.ResetAt, r.Monthly?.ResetAt }.Min()!.Value;

    internal RotationPlan? Observe(RotationPolicy policy, string active, string marker,
        IReadOnlyDictionary<string, RotationReading> fresh, bool running, DateTimeOffset now)
    {
        var previous = _running;
        Reset();
        var ring = policy.Members;
        var minimum = policy.MinimumPercent ?? 0;
        var i = Array.FindIndex(ring, m => m.Name == active);
        if (i < 0 || !fresh.TryGetValue(active, out var current) || !current.Ready ||
            !ring[i].Matches(current) ||
            AtOrBelowMinimum(current.Usage, now, minimum) != true)
            return null;
        if (policy.Legacy)
        {
            if (running)
            {
                _running = new(policy.Revision, active, marker, now);
                return null;
            }
            if (previous is null || previous.Revision != policy.Revision || previous.Active != active ||
                previous.Marker != marker || now < previous.At || now - previous.At > TimeSpan.FromMinutes(8))
                return null;
        }
        for (var offset = 1; offset < ring.Length; ++offset)
        {
            var candidate = ring[(i + offset) % ring.Length];
            if (fresh.TryGetValue(candidate.Name, out var next) && next.Ready &&
                candidate.Matches(next) && current.IsDifferentLogin(next) &&
                AtOrBelowMinimum(next.Usage, now, minimum) == false)
                return new(active, candidate.Name, current.Version, next.Version, marker,
                    new[] { ValidUntil(current.Usage), ValidUntil(next.Usage) }.Min());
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
            if (active is null || policy.Members.Length < 2 || switcher.HasPendingProfileLogin() ||
                !string.Equals(db.GetSelectedCodexHome() ?? CodexHomeLocator.FindCodexHome(), home, StringComparison.OrdinalIgnoreCase) ||
                !files.FileExists(layout.AuthJsonPath) || !files.FileExists(layout.ActiveProfilePath))
            { Reset(); return; }

            var now = DateTimeOffset.UtcNow;
            var running = switcher.IsCodexRunning();
            var source = policy.Members.FirstOrDefault(m => m.Name == active);
            if (source == null) { Reset(); return; }
            var below = fresh.TryGetValue(active, out var current) && source.Matches(current) && current.Ready
                ? AtOrBelowMinimum(current.Usage, now, policy.MinimumPercent ?? 0) : null;
            DiagnosticLogWorker.Record(db, OperationEvent.RotationCheck,
                below.HasValue ? OperationResult.Success : OperationResult.Partial);
            var plan = Observe(policy, active, files.ReadAllText(layout.ActiveProfilePath), fresh, running, now);
            if (plan is null)
            {
                if (below == true && !policy.Legacy)
                    DiagnosticLogWorker.Record(db, OperationEvent.RotationNoTarget, OperationResult.Partial);
                return;
            }
            var cooldown = RotationPolicy.Key(home) + ".after";
            if (long.TryParse(db.GetSetting(cooldown), out var until) && now.ToUnixTimeSeconds() < until)
            {
                DiagnosticLogWorker.Record(db, OperationEvent.RotationRetry, OperationResult.Partial);
                return;
            }

            if (running)
            {
                var prepared = await switcher.PrepareRotationAsync(plan, policy.ContinueInterrupted && !policy.Legacy, token);
                if (prepared is null)
                {
                    DiagnosticLogWorker.Record(db, OperationEvent.RotationDeferred, OperationResult.Partial);
                    return;
                }
                plan = prepared;
            }
            token.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= plan.ValidUntil) return;
            // Persist before the attempt so a failed write or restart cannot cause a loop.
            // A normal pool refresh takes just over a minute. A failed attempt
            // can retry on that next fresh reading. Keep the legacy exit policy.
            var retryAt = DateTimeOffset.UtcNow.AddMinutes(policy.Legacy ? 10 : 1);
            db.SetSetting(cooldown, retryAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
            var result = await switcher.SwitchToAsync(plan.Target, token, null, plan);
            DiagnosticLogWorker.Record(db, OperationEvent.RotationSwitch,
                result.Success ? OperationResult.Success : OperationResult.Failed);
            if (result.Success)
            {
                if (plan.Interrupted is { Chats.Length: > 0 })
                    DiagnosticLogWorker.Record(db, OperationEvent.RotationContinue,
                        result.Continuation is { RequiresReview: false } ? OperationResult.Success : OperationResult.Partial);
                if (!policy.Legacy) db.SetSetting(cooldown, "");
                UsageRefreshWorker.RequestRefresh(db);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Reset();
            DiagnosticLogWorker.Record(db, OperationEvent.RotationSwitch, OperationResult.Failed);
        }
    }
}
