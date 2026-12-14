using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace CodexAccountSwitcher.Core;

internal static class UsageRefreshWorker
{
    public static async Task RunAsync(SqliteAppDatabase database, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var nextDue = DateTimeOffset.MinValue;
        var nextPoolCheck = DateTimeOffset.MinValue;
        var rotation = new QuotaRotation();
        string? lastRequest = null;
        do
        {
            try
            {
                var requested = database.GetSetting("usageRefreshRequested");
                var poolOnly = DateTimeOffset.UtcNow < nextDue && requested == lastRequest;
                if (poolOnly && DateTimeOffset.UtcNow < nextPoolCheck)
                    continue;

                var home = database.GetSelectedCodexHome() ?? CodexHomeLocator.FindCodexHome();
                if (home is not null && CodexHomeLocator.LooksLikeCodexHome(home))
                {
                    var layout = CodexHomeLayout.FromHome(home);
                    var files = new RealFileSystem();
                    var switcher = AccountSwitcherService.CreateDefault(layout, database);
                    await RefreshAsync(database, layout, switcher, files, client, cancellationToken, rotation, poolOnly);
                }
                else rotation.Reset();
                lastRequest = requested;
                nextPoolCheck = DateTimeOffset.UtcNow.AddMinutes(1);
                if (!poolOnly) nextDue = DateTimeOffset.UtcNow.AddMinutes(5);
            }
            catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
            {
                rotation.Reset();
                DiagnosticLogWorker.Record(database, OperationEvent.LimitsRefresh, OperationResult.Failed);
            }
        } while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    internal static void RequestRefresh(SqliteAppDatabase database)
    {
        try { database.SetSetting("usageRefreshRequested", DateTimeOffset.UtcNow.ToString("O")); }
        catch (SqliteException) { /* The worker also refreshes on its regular interval. */ }
    }

    internal static async Task RefreshAsync(SqliteAppDatabase database, CodexHomeLayout layout,
        AccountSwitcherService switcher, IFileSystem files, HttpClient client, CancellationToken cancellationToken,
        QuotaRotation? rotation = null, bool poolOnly = false)
    {
        await using var refreshGuard = await ApplicationOperationGate.AcquireAsync(database, cancellationToken, "limits");
        var credentials = new ProfileCredentialStore(layout, files);
        List<UsageInput> inputs;
        string? original;
        string? originalMarker;
        RotationPolicy? policy;
        await using (await ApplicationOperationGate.AcquireAsync(database, cancellationToken))
        {
            policy = rotation is null ? null : RotationPolicy.Read(database, layout.CodexHome);
            if (poolOnly && (policy is null || policy.Legacy || policy.Members.Length < 2)) return;
            original = switcher.ReadActiveProfile();
            originalMarker = policy is { Members.Length: > 0 } && files.FileExists(layout.ActiveProfilePath)
                ? files.ReadAllText(layout.ActiveProfilePath) : null;
            var pool = poolOnly ? policy!.Members.Select(member => member.Name).ToHashSet() : null;
            if (pool is not null && (original is null || !pool.Contains(original))) return;
            inputs = switcher.ListProfiles().Where(profile => pool is null || pool.Contains(profile.Name)).Select(profile =>
                ReadInput(profile.Name, layout, original, credentials, files)).ToList();
        }
        var usage = new CodexUsageService(client);
        var trackGrants = database.TracksBankedEvents(layout.CodexHome);
        using var concurrency = new SemaphoreSlim(3);
        try
        {
            var outcomes = await Task.WhenAll(inputs.Select(async input =>
            {
                await concurrency.WaitAsync(cancellationToken);
                try
                {
                    var data = input.Bytes is not null
                        ? await usage.FetchAsync(input.Bytes, cancellationToken, trackGrants)
                        : CodexUsageResult.Failed(input.Error!);
                    return (input, data);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException ||
                    ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    return (input, CodexUsageResult.Failed("Сервис лимитов временно недоступен.") with { Retryable = true });
                }
                finally
                {
                    concurrency.Release();
                }
            }));

            var accepted = 0;
            var written = 0;
            await using (await ApplicationOperationGate.AcquireAsync(database, cancellationToken))
            {
                var profileList = switcher.ListProfiles();
                var currentProfiles = profileList.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var readyProfiles = profileList.Where(p => p.Readiness == ProfileReadiness.Ready)
                    .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var fresh = new Dictionary<string, RotationReading>(StringComparer.OrdinalIgnoreCase);
                var old = database.ReadLimits(layout.CodexHome);
                var sampled = new Dictionary<string, ResetSample>(StringComparer.OrdinalIgnoreCase);
                var active = switcher.ReadActiveProfile();
                foreach (var (input, data) in outcomes)
                {
                    if (!currentProfiles.Contains(input.Name))
                        continue;
                    var current = ReadInput(input.Name, layout, active, credentials, files);
                    var sameCredential = current.Version == input.Version;
                    Zero(current.Bytes);
                    if (!sameCredential)
                        continue;
                    database.SaveLimits(layout.CodexHome, input.Name, input.Version, data, retainPrior: data.Retryable);
                    if (policy is not null && policy.Members.Any(m => m.Name == input.Name))
                        fresh[input.Name] = new(data, input.Version, readyProfiles.Contains(input.Name),
                            LocalSidebarTransfer.ReadOwnerKey(input.Bytes));
                    old.TryGetValue(input.Name, out var previous);
                    sampled[input.Name] = new(input.Name, "", input.Bytes != null, previous, data);
                    written++;
                    if (data.Success)
                        accepted++;
                }
                var samples = profileList.Select(p => sampled.TryGetValue(p.Name, out var sample)
                    ? sample with { DisplayName = p.DisplayName }
                    : new ResetSample(p.Name, p.DisplayName, true, null, null)).ToArray();
                if (!poolOnly) database.ReconcileResetSamples(layout.CodexHome, samples, DateTimeOffset.UtcNow);
                if (rotation is not null)
                {
                    var unchanged = active == original && originalMarker is not null &&
                        files.FileExists(layout.ActiveProfilePath) && files.ReadAllText(layout.ActiveProfilePath) == originalMarker &&
                        policy!.Revision == RotationPolicy.Read(database, layout.CodexHome).Revision;
                    await rotation.AfterRefreshAsync(database, layout, switcher, files,
                        unchanged ? active : null, fresh, cancellationToken);
                }
            }

            if (written != 0)
                DiagnosticLogWorker.Record(database, OperationEvent.LimitsRefresh,
                    accepted == written ? OperationResult.Success : accepted == 0 ? OperationResult.Failed : OperationResult.Partial);
        }
        finally
        {
            foreach (var input in inputs)
                Zero(input.Bytes);
        }
    }

    internal static (string Version, string? OwnerKey) ReadRotationBinding(string name, CodexHomeLayout layout,
        string? active, ProfileCredentialStore credentials, IFileSystem files)
    {
        var input = ReadInput(name, layout, active, credentials, files);
        try { return (input.Version, LocalSidebarTransfer.ReadOwnerKey(input.Bytes)); }
        finally { Zero(input.Bytes); }
    }

    internal static string ReadCredentialVersion(string name, CodexHomeLayout layout, string? active,
        ProfileCredentialStore credentials, IFileSystem files)
    {
        var input = ReadInput(name, layout, active, credentials, files);
        Zero(input.Bytes);
        return input.Version;
    }

    private static UsageInput ReadInput(string name, CodexHomeLayout layout, string? active,
        ProfileCredentialStore credentials, IFileSystem files)
    {
        byte[]? bytes = null;
        try
        {
            if (string.Equals(active, name, StringComparison.OrdinalIgnoreCase) &&
                files.FileExists(layout.AuthJsonPath))
                bytes = files.ReadAllBytes(layout.AuthJsonPath);
            else if (credentials.HasCredentials(name))
                bytes = credentials.Read(name);

            if (bytes is null)
                return new(name, null, "missing", "Вход не сохранён.");
            AuthDocumentValidator.Validate(bytes);
            return new(name, bytes, Convert.ToHexString(SHA256.HashData(bytes)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException)
        {
            Zero(bytes);
            return new(name, null, "invalid", "Проверьте сохранённый вход.");
        }
    }

    private static void Zero(byte[]? bytes)
    {
        if (bytes is not null)
            CryptographicOperations.ZeroMemory(bytes);
    }

    private sealed record UsageInput(string Name, byte[]? Bytes, string Version, string? Error);
}
