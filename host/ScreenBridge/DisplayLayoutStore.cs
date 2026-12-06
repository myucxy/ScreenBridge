using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenBridge;

sealed record DisplayLayoutEntry(
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("receiver_fingerprint")] string ReceiverFingerprint,
    [property: JsonPropertyName("connector")] string Connector,
    [property: JsonPropertyName("edid_sha256")] string? EdidSha256,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("rotation")] int Rotation = 0);

sealed record DisplayLayoutProfile(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("updated_at_utc")] string UpdatedAtUtc,
    [property: JsonPropertyName("physical_context_key")] string PhysicalContextKey,
    [property: JsonPropertyName("entries")] List<DisplayLayoutEntry> Entries);

sealed class DisplayLayoutDocument
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("auto_restore")]
    public bool AutoRestore { get; set; } = true;

    [JsonPropertyName("active_profile_by_context")]
    public Dictionary<string, string> ActiveProfileByContext { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("profiles")]
    public List<DisplayLayoutProfile> Profiles { get; set; } = [];
}

sealed class DisplayLayoutStore
{
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    readonly string _path;
    readonly object _gate = new();
    DisplayLayoutDocument _document;

    internal DisplayLayoutStore(string settingsFolder)
    {
        _path = Path.Combine(settingsFolder, "display-layouts.json");
        _document = LoadFromDisk();
    }

    internal bool AutoRestore
    {
        get { lock (_gate) return _document.AutoRestore; }
    }

    internal void SetAutoRestore(bool enabled)
    {
        lock (_gate)
        {
            if (_document.AutoRestore == enabled) return;
            _document.AutoRestore = enabled;
            SaveLocked();
        }
    }

    internal IReadOnlyList<DisplayLayoutProfile> ListProfiles()
    {
        lock (_gate)
        {
            return _document.Profiles.Select(CloneProfile).ToArray();
        }
    }

    internal DisplayLayoutProfile? GetProfile(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        lock (_gate)
        {
            var found = _document.Profiles.FirstOrDefault(p => StringComparer.Ordinal.Equals(p.Id, profileId));
            return found is null ? null : CloneProfile(found);
        }
    }

    internal string? GetActiveProfileId(string contextKey)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(contextKey) &&
                _document.ActiveProfileByContext.TryGetValue(contextKey, out var activeId) &&
                _document.Profiles.Any(p => StringComparer.Ordinal.Equals(p.Id, activeId)))
                return activeId;
            return _document.Profiles.Count > 0 ? _document.Profiles[0].Id : null;
        }
    }

    internal DisplayLayoutProfile? GetActiveProfile(string contextKey)
    {
        lock (_gate)
        {
            var id = GetActiveProfileIdLocked(contextKey);
            if (id is null) return null;
            var found = _document.Profiles.FirstOrDefault(p => StringComparer.Ordinal.Equals(p.Id, id));
            return found is null ? null : CloneProfile(found);
        }
    }

    internal void SetActiveProfile(string contextKey, string profileId)
    {
        if (string.IsNullOrWhiteSpace(contextKey) || string.IsNullOrWhiteSpace(profileId)) return;
        lock (_gate)
        {
            if (_document.Profiles.All(p => !StringComparer.Ordinal.Equals(p.Id, profileId))) return;
            if (_document.ActiveProfileByContext.TryGetValue(contextKey, out var existing) &&
                StringComparer.Ordinal.Equals(existing, profileId))
                return;
            _document.ActiveProfileByContext[contextKey] = profileId;
            SaveLocked();
        }
    }

    internal DisplayLayoutProfile EnsureActiveProfile(string contextKey, string defaultName)
    {
        lock (_gate)
        {
            var activeId = GetActiveProfileIdLocked(contextKey);
            if (activeId is not null)
            {
                var existing = _document.Profiles.First(p => StringComparer.Ordinal.Equals(p.Id, activeId));
                if (!string.IsNullOrWhiteSpace(contextKey) &&
                    (!_document.ActiveProfileByContext.TryGetValue(contextKey, out var bound) ||
                     !StringComparer.Ordinal.Equals(bound, existing.Id)))
                {
                    _document.ActiveProfileByContext[contextKey] = existing.Id;
                    SaveLocked();
                }
                return CloneProfile(existing);
            }

            var created = new DisplayLayoutProfile(
                Id: Guid.NewGuid().ToString("N")[..12],
                Name: SanitizeName(defaultName),
                UpdatedAtUtc: DateTimeOffset.UtcNow.ToString("O"),
                PhysicalContextKey: contextKey,
                Entries: []);
            _document.Profiles.Add(created);
            if (!string.IsNullOrWhiteSpace(contextKey))
                _document.ActiveProfileByContext[contextKey] = created.Id;
            SaveLocked();
            return CloneProfile(created);
        }
    }

    internal DisplayLayoutProfile CreateProfile(string name, string contextKey, IReadOnlyList<DisplayLayoutEntry> entries, bool makeActive = true)
    {
        lock (_gate)
        {
            var created = new DisplayLayoutProfile(
                Id: Guid.NewGuid().ToString("N")[..12],
                Name: SanitizeName(name),
                UpdatedAtUtc: DateTimeOffset.UtcNow.ToString("O"),
                PhysicalContextKey: contextKey,
                Entries: entries.Select(e => e with { Rotation = 0 }).ToList());
            _document.Profiles.Add(created);
            if (makeActive && !string.IsNullOrWhiteSpace(contextKey))
                _document.ActiveProfileByContext[contextKey] = created.Id;
            SaveLocked();
            return CloneProfile(created);
        }
    }

    /// <summary>
    /// Non-destructively merges live connected entries into the target profile,
    /// preserving entries belonging to currently offline or unchecked receivers.
    /// </summary>
    internal DisplayLayoutProfile? MergeProfileEntries(string profileId, string contextKey, IReadOnlyList<DisplayLayoutEntry> liveEntries)
    {
        lock (_gate)
        {
            var index = _document.Profiles.FindIndex(p => StringComparer.Ordinal.Equals(p.Id, profileId));
            if (index < 0) return null;
            var current = _document.Profiles[index];
            var merged = new List<DisplayLayoutEntry>(current.Entries.Count + liveEntries.Count);

            foreach (var old in current.Entries)
            {
                var replacedByConnector = liveEntries.Any(live =>
                    DisplayTopologyEngine.MatchesReceiver(old, live.DeviceId, live.ReceiverFingerprint) &&
                    StringComparer.Ordinal.Equals(old.Connector, live.Connector));
                var replacedByUniqueEdid = !replacedByConnector &&
                    !string.IsNullOrWhiteSpace(old.EdidSha256) &&
                    current.Entries.Count(entry =>
                        DisplayTopologyEngine.MatchesReceiver(entry, old.DeviceId, old.ReceiverFingerprint) &&
                        StringComparer.OrdinalIgnoreCase.Equals(entry.EdidSha256, old.EdidSha256)) == 1 &&
                    liveEntries.Count(live =>
                        DisplayTopologyEngine.MatchesReceiver(live, old.DeviceId, old.ReceiverFingerprint) &&
                        StringComparer.OrdinalIgnoreCase.Equals(live.EdidSha256, old.EdidSha256)) == 1;
                if (!replacedByConnector && !replacedByUniqueEdid) merged.Add(old);
            }
            foreach (var live in liveEntries)
                merged.Add(live with { Rotation = 0 });

            var updated = current with
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                PhysicalContextKey = string.IsNullOrWhiteSpace(contextKey) ? current.PhysicalContextKey : contextKey,
                Entries = merged
            };
            _document.Profiles[index] = updated;
            if (!string.IsNullOrWhiteSpace(contextKey))
                _document.ActiveProfileByContext[contextKey] = updated.Id;
            SaveLocked();
            return CloneProfile(updated);
        }
    }

    internal bool RenameProfile(string profileId, string newName)
    {
        var clean = SanitizeName(newName);
        if (string.IsNullOrWhiteSpace(clean)) return false;
        lock (_gate)
        {
            var index = _document.Profiles.FindIndex(p => StringComparer.Ordinal.Equals(p.Id, profileId));
            if (index < 0) return false;
            var current = _document.Profiles[index];
            _document.Profiles[index] = current with
            {
                Name = clean,
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            };
            SaveLocked();
            return true;
        }
    }

    internal bool DeleteProfile(string profileId)
    {
        lock (_gate)
        {
            var removed = _document.Profiles.RemoveAll(p => StringComparer.Ordinal.Equals(p.Id, profileId)) > 0;
            if (!removed) return false;
            var staleContexts = _document.ActiveProfileByContext
                .Where(pair => StringComparer.Ordinal.Equals(pair.Value, profileId))
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var ctx in staleContexts)
                _document.ActiveProfileByContext.Remove(ctx);
            SaveLocked();
            return true;
        }
    }

    internal bool RemoveReceiver(string? deviceId, string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(deviceId) && string.IsNullOrWhiteSpace(fingerprint)) return false;
        lock (_gate)
        {
            var changed = false;
            for (var i = 0; i < _document.Profiles.Count; i++)
            {
                var profile = _document.Profiles[i];
                var kept = profile.Entries
                    .Where(entry => !DisplayTopologyEngine.MatchesReceiver(entry, deviceId, fingerprint))
                    .ToList();
                if (kept.Count != profile.Entries.Count)
                {
                    _document.Profiles[i] = profile with
                    {
                        UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                        Entries = kept
                    };
                    changed = true;
                }
            }
            if (changed) SaveLocked();
            return changed;
        }
    }

    string? GetActiveProfileIdLocked(string contextKey)
    {
        if (!string.IsNullOrWhiteSpace(contextKey) &&
            _document.ActiveProfileByContext.TryGetValue(contextKey, out var activeId) &&
            _document.Profiles.Any(p => StringComparer.Ordinal.Equals(p.Id, activeId)))
            return activeId;
        return _document.Profiles.Count > 0 ? _document.Profiles[0].Id : null;
    }

    static DisplayLayoutProfile CloneProfile(DisplayLayoutProfile profile) =>
        profile with { Entries = [.. profile.Entries] };

    static string SanitizeName(string name)
    {
        var trimmed = (name ?? "").Trim();
        return trimmed.Length > 48 ? trimmed[..48] : trimmed;
    }

    DisplayLayoutDocument LoadFromDisk()
    {
        if (!File.Exists(_path)) return new DisplayLayoutDocument();
        try
        {
            var doc = JsonSerializer.Deserialize<DisplayLayoutDocument>(File.ReadAllText(_path), JsonOptions);
            if (doc is null) return new DisplayLayoutDocument();
            doc.ActiveProfileByContext ??= new Dictionary<string, string>(StringComparer.Ordinal);
            doc.Profiles = (doc.Profiles ?? [])
                .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id))
                .Select(p => p with
                {
                    Name = SanitizeName(p.Name),
                    PhysicalContextKey = p.PhysicalContextKey ?? "",
                    Entries = (p.Entries ?? []).Where(e => e is not null).ToList()
                })
                .ToList();
            return doc;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            try
            {
                var backup = _path + ".corrupt";
                if (File.Exists(_path)) File.Copy(_path, backup, overwrite: true);
            }
            catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException) { }
            return new DisplayLayoutDocument();
        }
    }

    void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var temp = _path + ".pending";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(_document, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                try { File.Delete(temp); } catch (IOException) { }
        }
    }
}
