using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Net.Http.Headers;

namespace DigitalFortress.Web.Services;

public sealed class UserProfileRequestException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed record UserProfileSnapshot(JsonElement Profile, string ETag);
public sealed record UserProfileSiteCreation(JsonElement Site, UserProfileSnapshot Snapshot);
public sealed record UserProfileMigration(string Outcome, UserProfileSnapshot Snapshot);

/// <summary>
/// Shared account-private operations for validated Blazor principals and bearer HTTP callers.
/// </summary>
public sealed class UserProfileService(IUserProfileProvider provider, UserProfileStoreOptions options)
{
    internal string? InstanceId => options.InstanceId?.Trim();

    // @spec AUTH-038 SITE-045
    public UserProfileChangeSubscription Subscribe(ClaimsPrincipal principal) =>
        provider.Subscribe(ResolveIdentity(principal, options));

    // @spec AUTH-029 AUTH-031 SITE-038 SITE-042
    public async Task<UserProfileSnapshot> GetAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        var identity = ResolveIdentity(principal, options);
        return Snapshot(identity, await provider.GetAsync(identity, cancellationToken));
    }

    // @spec AUTH-032 SITE-039 SITE-041 SITE-044
    public async Task<UserProfileSnapshot> PatchAsync(
        ClaimsPrincipal principal, string? ifMatch, JsonElement patch, CancellationToken cancellationToken = default)
    {
        RequirePrecondition(ifMatch);
        ValidateRequest(patch);
        RequireKeys(patch, "settings", "sites");
        var identity = ResolveIdentity(principal, options);
        var current = await provider.GetAsync(identity, cancellationToken);
        Match(identity, current, ifMatch!);
        var profile = EditableProfile(current);
        var migration = MigrationState(current);
        if (patch.TryGetProperty("settings", out var settings))
        {
            if (settings.ValueKind != JsonValueKind.Null)
            {
                RequireObject(settings);
                RequireKeys(settings, "hideOfflineApps");
            }
            if (settings.ValueKind == JsonValueKind.Null ||
                settings.TryGetProperty("hideOfflineApps", out var value) && value.ValueKind == JsonValueKind.Null)
                migration["hideOfflineAppsBlocked"] = true;
        }
        var normalizedPatch = JsonNode.Parse(patch.GetRawText())!.AsObject();
        if (patch.TryGetProperty("sites", out var sites) && sites.ValueKind != JsonValueKind.Null)
        {
            RequireObject(sites);
            foreach (var site in sites.EnumerateObject())
            {
                if (!UserProfileValidation.IsSiteId(site.Name))
                    throw BadRequest("A site ID must be a UUID.");
                if (!profile["sites"]!.AsObject().ContainsKey(site.Name))
                    throw new UserProfileRequestException(404, "The personal site does not exist.");
                if (site.Value.ValueKind != JsonValueKind.Null)
                {
                    RequireObject(site.Value);
                    RequireKeys(site.Value, "name", "url", "description", "icon", "categories");
                    NormalizeSite(normalizedPatch["sites"]![site.Name]!.AsObject());
                }
            }
        }
        Merge(profile, ToElement(normalizedPatch));
        profile["settings"] ??= new JsonObject();
        profile["sites"] ??= new JsonObject();
        ValidateCandidate(profile);
        return await SaveAsync(identity, current, profile, migration, cancellationToken);
    }

    // @spec AUTH-033 SITE-039 SITE-043
    public async Task<UserProfileSiteCreation> CreateSiteAsync(
        ClaimsPrincipal principal, string? ifMatch, JsonElement site, CancellationToken cancellationToken = default)
    {
        RequirePrecondition(ifMatch);
        ValidateRequest(site);
        RequireKeys(site, "name", "url", "description", "icon", "categories");
        var identity = ResolveIdentity(principal, options);
        var current = await provider.GetAsync(identity, cancellationToken);
        Match(identity, current, ifMatch!);
        var profile = EditableProfile(current);
        var id = Guid.NewGuid().ToString("D");
        var normalizedSite = JsonNode.Parse(site.GetRawText())!.AsObject();
        foreach (var optional in new[] { "description", "icon", "categories" })
            if (normalizedSite.TryGetPropertyValue(optional, out var value) && value is null)
                normalizedSite.Remove(optional);
        NormalizeSite(normalizedSite);
        profile["sites"]![id] = normalizedSite;
        ValidateCandidate(profile);
        var snapshot = await SaveAsync(identity, current, profile, MigrationState(current), cancellationToken);
        var createdSite = profile["sites"]![id]!.DeepClone().AsObject();
        createdSite["id"] = id;
        return new(ToElement(createdSite), snapshot);
    }

    // @spec AUTH-033 SITE-042 SITE-044
    public async Task<UserProfileSnapshot> ResetAsync(
        ClaimsPrincipal principal, string? ifMatch, CancellationToken cancellationToken = default)
    {
        RequirePrecondition(ifMatch);
        var identity = ResolveIdentity(principal, options);
        var current = await provider.GetAsync(identity, cancellationToken);
        Match(identity, current, ifMatch!);
        var profile = EditableProfile(current);
        profile["settings"] = new JsonObject();
        profile["sites"] = new JsonObject();
        var migration = MigrationState(current);
        migration["hideOfflineAppsBlocked"] = true;
        ValidateCandidate(profile);
        return await SaveAsync(identity, current, profile, migration, cancellationToken);
    }

    // @spec AUTH-034 SITE-044
    public async Task<UserProfileMigration> MigrateHideOfflineAppsAsync(
        ClaimsPrincipal principal, string? ifMatch, JsonElement request, CancellationToken cancellationToken = default)
    {
        RequirePrecondition(ifMatch);
        ValidateRequest(request);
        RequireKeys(request, "idempotencyId", "hideOfflineApps");
        if (!request.TryGetProperty("idempotencyId", out var idValue) ||
            idValue.ValueKind != JsonValueKind.String ||
            !Guid.TryParseExact(idValue.GetString(), "D", out var id) || id == Guid.Empty ||
            !request.TryGetProperty("hideOfflineApps", out var preference) ||
            preference.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw BadRequest("Migration requires a UUID idempotencyId and boolean hideOfflineApps.");
        var identity = ResolveIdentity(principal, options);
        var current = await provider.GetAsync(identity, cancellationToken);
        var migration = MigrationState(current);
        var key = id.ToString("D");
        var value = preference.GetBoolean();
        if (Replay(migration, key, value) is { } replay)
            return new(replay, Snapshot(identity, current));
        Match(identity, current, ifMatch!);
        var profile = EditableProfile(current);
        var outcome = profile["settings"]!.AsObject().ContainsKey("hideOfflineApps") ||
            migration["hideOfflineAppsBlocked"]?.GetValue<bool>() == true ? "skipped" : "imported";
        if (outcome == "imported")
            profile["settings"]!["hideOfflineApps"] = value;
        var operations = migration["hideOfflineAppsOperations"] as JsonObject ?? new JsonObject();
        if (operations.Parent is null)
            migration["hideOfflineAppsOperations"] = operations;
        operations[key] = new JsonObject { ["hideOfflineApps"] = value, ["outcome"] = outcome };
        if (JsonSerializer.SerializeToUtf8Bytes(migration, WebJsonContext.Default.JsonObject).Length > UserProfileValidation.MaxMigrationStateBytes)
            throw new UserProfileRequestException(413, "The migration history limit has been reached.");
        ValidateCandidate(profile);
        try
        {
            return new(outcome, await SaveAsync(identity, current, profile, migration, cancellationToken));
        }
        catch (UserProfileRequestException exception) when (exception.StatusCode == 412)
        {
            // A concurrent identical migration may have committed before our atomic write.
            var latest = await provider.GetAsync(identity, cancellationToken);
            var recorded = Replay(MigrationState(latest), key, value);
            if (recorded is null) throw;
            return new(recorded, Snapshot(identity, latest));
        }
    }

    public static void RequirePrecondition(string? ifMatch)
    {
        if (string.IsNullOrEmpty(ifMatch))
            throw new UserProfileRequestException(428, "A specific strong If-Match profile ETag is required.");
        if (!EntityTagHeaderValue.TryParse(ifMatch, out var tag) || tag.IsWeak || tag.Tag == "*")
            throw BadRequest("If-Match must contain one specific strong ETag.");
    }

    internal static UserProfileIdentity ResolveIdentity(ClaimsPrincipal principal, UserProfileStoreOptions options)
    {
        var authenticated = principal.Identities.Where(identity => identity.IsAuthenticated).ToArray();
        var issuers = authenticated.SelectMany(i => i.FindAll("iss")).Select(c => c.Value).ToArray();
        var subjects = authenticated.SelectMany(i => i.FindAll("sub")).Select(c => c.Value).ToArray();
        if (authenticated.Length == 0)
            throw new UserProfileRequestException(401, "An authenticated profile identity is required.");
        if (issuers.Length != 1 || subjects.Length != 1 || string.IsNullOrWhiteSpace(subjects[0]) ||
            !Uri.TryCreate(issuers[0], UriKind.Absolute, out var issuer) || issuer.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(issuer.UserInfo) || !string.IsNullOrEmpty(issuer.Fragment))
            throw new UserProfileRequestException(403, "The authenticated identity lacks a unique issuer and subject.");
        if (string.IsNullOrWhiteSpace(options.InstanceId))
            throw new UserProfileUnavailableException("User profile storage is not configured.");
        return new(issuers[0], subjects[0]);
    }

    private UserProfileSnapshot Snapshot(UserProfileIdentity identity, UserProfileRecord? record)
    {
        if (record is not null && record.InstanceId != options.InstanceId!.Trim())
            throw new UserProfileDataException("Stored profile instance does not match the configured scope.");
        var profile = EditableProfile(record);
        profile["instanceId"] = record?.InstanceId ?? options.InstanceId!.Trim();
        var representation = ToElement(profile);
        UserProfileValidation.ValidateProfile(representation);
        var validator = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["Issuer"] = identity.Issuer,
            ["Subject"] = identity.Subject,
            ["Generation"] = record?.Generation,
            ["Profile"] = profile.DeepClone()
        }, WebJsonContext.Default.JsonObject);
        return new(representation, $"\"{Convert.ToHexString(SHA256.HashData(validator))}\"");
    }

    private void Match(UserProfileIdentity identity, UserProfileRecord? record, string tag)
    {
        if (Snapshot(identity, record).ETag != EntityTagHeaderValue.Parse(tag).ToString())
            throw new UserProfileRequestException(412, "The profile has changed since it was read.");
    }

    private async Task<UserProfileSnapshot> SaveAsync(UserProfileIdentity identity, UserProfileRecord? current,
        JsonObject profile, JsonObject migration, CancellationToken cancellationToken)
    {
        try
        {
            var data = ToElement(profile);
            var state = ToElement(migration);
            var saved = current is null
                ? await provider.CreateAsync(identity, data, state, cancellationToken)
                : await provider.UpdateAsync(identity, current.Generation, data, state, cancellationToken);
            return Snapshot(identity, saved);
        }
        catch (UserProfileConflictException)
        {
            throw new UserProfileRequestException(412, "The profile changed during the conditional write.");
        }
    }

    private static JsonObject EditableProfile(UserProfileRecord? current)
    {
        if (current is null)
            return new JsonObject { ["schemaVersion"] = 1, ["settings"] = new JsonObject(), ["sites"] = new JsonObject() };
        UserProfileValidation.ValidateProfile(current.Profile);
        return JsonNode.Parse(current.Profile.GetRawText())!.AsObject();
    }

    private static JsonObject MigrationState(UserProfileRecord? current)
    {
        var state = current?.MigrationState is { } value ? JsonNode.Parse(value.GetRawText())!.AsObject() : new JsonObject();
        if (state["hideOfflineAppsBlocked"] is { } blocked && (blocked is not JsonValue flag || !flag.TryGetValue<bool>(out _)) ||
            state["hideOfflineAppsOperations"] is { } operations && operations is not JsonObject)
            throw new UserProfileDataException("Stored profile migration metadata is invalid.");
        state["hideOfflineAppsBlocked"] ??= false;
        return state;
    }

    private static string? Replay(JsonObject migration, string id, bool value)
    {
        if (migration["hideOfflineAppsOperations"]?[id] is not { } record) return null;
        if (record is not JsonObject operation ||
            operation["hideOfflineApps"] is not JsonValue flag || !flag.TryGetValue<bool>(out var submitted) ||
            operation["outcome"] is not JsonValue result || !result.TryGetValue<string>(out var outcome) ||
            outcome is not ("imported" or "skipped"))
            throw new UserProfileDataException("Stored migration outcome is invalid.");
        if (submitted != value)
            throw new UserProfileRequestException(409, "The idempotency ID was already used with a different body.");
        return outcome;
    }

    private static void NormalizeSite(JsonObject site)
    {
        foreach (var field in new[] { "name", "url", "description" })
            if (site[field] is JsonValue value && value.TryGetValue<string>(out var text))
                site[field] = text.Trim();
        if (site["categories"] is JsonArray categories)
        {
            if (categories.Count > 20) throw BadRequest("A personal site cannot have more than 20 categories.");
            var normalized = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var category in categories)
            {
                if (category is not JsonValue value || !value.TryGetValue<string>(out var text))
                    throw BadRequest("Categories must be strings.");
                text = text.Trim();
                if (seen.Add(text)) normalized.Add((JsonNode)JsonValue.Create(text));
            }
            site["categories"] = normalized;
        }
    }

    private void ValidateCandidate(JsonObject profile)
    {
        try
        {
            var representation = profile.DeepClone().AsObject();
            representation["instanceId"] = options.InstanceId!.Trim();
            UserProfileValidation.ValidateProfile(ToElement(representation));
        }
        catch (UserProfileDataException exception)
        {
            throw BadRequest(exception.Message);
        }
    }

    private static void Merge(JsonObject target, JsonElement patch)
    {
        foreach (var property in patch.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Null)
                target.Remove(property.Name);
            else if (property.Value.ValueKind == JsonValueKind.Object)
            {
                if (target[property.Name] is not JsonObject nested)
                {
                    nested = new JsonObject();
                    target[property.Name] = nested;
                }
                Merge(nested, property.Value);
            }
            else
                target[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
    }

    internal static void RejectDuplicates(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw BadRequest("Duplicate JSON members are not allowed.");
                RejectDuplicates(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) RejectDuplicates(item);
    }

    private static void ValidateRequest(JsonElement value)
    {
        if (JsonSerializer.SerializeToUtf8Bytes(value, WebJsonContext.Default.JsonElement).Length > UserProfileValidation.MaxProfileBytes)
            throw new UserProfileRequestException(413, "The profile request exceeds 256 KiB.");
        RequireObject(value);
        RejectDuplicates(value);
    }

    private static void RequireObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw BadRequest("A JSON object is required.");
    }

    private static void RequireKeys(JsonElement value, params string[] allowed)
    {
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw BadRequest($"Field '{property.Name}' is not editable.");
    }

    internal static JsonElement ToElement(JsonObject value) =>
        JsonSerializer.SerializeToElement(value, WebJsonContext.Default.JsonObject);

    private static UserProfileRequestException BadRequest(string message) => new(400, message);
}
