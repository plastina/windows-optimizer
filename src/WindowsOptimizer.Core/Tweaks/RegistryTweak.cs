namespace WindowsOptimizer.Core;

public sealed record RegistryEdit(
    RegHive Hive, string SubKey, string Name, RegValue Value, bool OnlyIfKeyExists = false)
{
    public string HivePrefix => Hive switch { RegHive.CurrentUser => "HKCU", RegHive.Users => "HKU", _ => "HKLM" };
    public string FullKey => $@"{HivePrefix}\{SubKey}";
    public string Display => $@"{FullKey}\{Name}";
}

/// <summary>Short constructors so the catalog reads like a list of settings.</summary>
public static class Reg
{
    public static RegistryEdit CuDword(string subKey, string name, int value, bool onlyIfKeyExists = false) =>
        new(RegHive.CurrentUser, subKey, name, RegValue.DWord(value), onlyIfKeyExists);

    public static RegistryEdit LmDword(string subKey, string name, int value, bool onlyIfKeyExists = false) =>
        new(RegHive.LocalMachine, subKey, name, RegValue.DWord(value), onlyIfKeyExists);

    /// <summary>A value of the .DEFAULT profile (HKU\.DEFAULT): what the sign-in screen and new accounts use.</summary>
    public static RegistryEdit DefaultProfileString(string subKey, string name, string value) =>
        new(RegHive.Users, @".DEFAULT\" + subKey, name, RegValue.Str(value));

    public static RegistryEdit CuString(string subKey, string name, string value) =>
        new(RegHive.CurrentUser, subKey, name, RegValue.Str(value));

    public static RegistryEdit LmString(string subKey, string name, string value) =>
        new(RegHive.LocalMachine, subKey, name, RegValue.Str(value));
}

/// <summary>
/// A tweak made of registry values. Apply remembers what was there before; Undo puts it back
/// (including deleting values and keys that did not exist).
/// </summary>
public class RegistryTweak : TweakBase
{
    public RegistryTweak(
        TweakContext ctx, string id, string name, string description,
        TweakCategory category, RiskLevel risk, params RegistryEdit[] edits)
        : base(ctx, id, name, description, category, risk)
    {
        Edits = edits;
    }

    protected IReadOnlyList<RegistryEdit> Edits { get; }

    /// <summary>Hides the tweak when this returns false, e.g. for settings of an app that isn't installed.</summary>
    public Func<bool>? Available { get; set; }

    public override bool IsAvailable() => Available?.Invoke() ?? true;

    /// <summary>Writing under HKLM needs administrator rights; HKCU does not.</summary>
    public override bool RequiresAdmin => NeedsAdmin || Edits.Any(e => e.Hive != RegHive.CurrentUser);

    private List<RegistryEdit> ActiveEdits() =>
        Edits.Where(e => !e.OnlyIfKeyExists || Ctx.Registry.KeyExists(e.Hive, e.SubKey)).ToList();

    public override TweakStatus GetStatus()
    {
        var edits = ActiveEdits();
        if (edits.Count == 0) return TweakStatus.Unknown;

        var matching = edits.Count(e => Ctx.Registry.GetValue(e.Hive, e.SubKey, e.Name) == e.Value);
        return matching == edits.Count ? TweakStatus.Applied
            : matching == 0 ? TweakStatus.NotApplied
            : TweakStatus.Partial;
    }

    public override IReadOnlyList<PreviewLine> Preview() =>
        ActiveEdits()
            .Select(e => new PreviewLine(
                e.Name,
                Ctx.Registry.GetValue(e.Hive, e.SubKey, e.Name)?.ToString() ?? "(not set)",
                e.Value.ToString(),
                e.FullKey))
            .ToList();

    public override TweakResult Apply()
    {
        var edits = ActiveEdits();
        var existing = Ctx.State.Load(Id);
        var snapshot = existing ?? new TweakSnapshot { TweakId = Id };

        // Keep the first snapshot: applying twice must never overwrite the user's original values.
        if (existing is null && edits.Count > 0)
        {
            foreach (var edit in edits) snapshot.Registry.Add(Capture(edit));
            OnBeforeApply(snapshot);
            Ctx.State.Save(snapshot);
        }
        else if (existing is not null)
        {
            // A newer version of the app may write values the saved snapshot doesn't know about. Add those, or Undo would miss them.
            var missing = edits.Where(e => !existing.Registry.Any(s => IsFor(s, e))).ToList();
            if (missing.Count > 0)
            {
                existing.Registry.AddRange(missing.Select(Capture));
                Ctx.State.Save(existing);
            }
        }

        var errors = new List<string>();
        foreach (var edit in edits)
        {
            try
            {
                Ctx.Registry.SetValue(edit.Hive, edit.SubKey, edit.Name, edit.Value);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                errors.Add($"{edit.Display}: {ex.Message}");
            }
        }

        if (errors.Count > 0)
        {
            if (existing is null && errors.Count == edits.Count) Ctx.State.Delete(Id);
            return TweakResult.Fail("Could not write: " + string.Join("; ", errors));
        }

        return TweakResult.Ok(OnApplied(snapshot) ?? "Applied.");
    }

    public override TweakResult Undo()
    {
        var snapshot = Ctx.State.Load(Id);
        if (snapshot is null) return TweakResult.Fail("No backup for this tweak; the app did not apply it.");

        var errors = new List<string>();
        foreach (var entry in snapshot.Registry)
        {
            try
            {
                if (entry.ToValue() is { } previous)
                    Ctx.Registry.SetValue(entry.Hive, entry.SubKey, entry.Name, previous);
                else
                    Ctx.Registry.DeleteValue(entry.Hive, entry.SubKey, entry.Name);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                errors.Add($"{entry.Name}: {ex.Message}");
            }
        }

        // Remove keys this tweak created, deepest first, and only if nothing else lives in them.
        foreach (var entry in snapshot.Registry
                     .Where(e => !e.KeyExisted)
                     .DistinctBy(e => (e.Hive, e.SubKey))
                     .OrderByDescending(e => e.SubKey.Length))
        {
            try { Ctx.Registry.DeleteKeyIfEmpty(entry.Hive, entry.SubKey); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }

        var extra = OnUndoing(snapshot);

        if (errors.Count > 0) return TweakResult.Fail("Could not restore: " + string.Join("; ", errors));

        Ctx.State.Delete(Id);
        return TweakResult.Ok(extra ?? "Restored to the previous value.");
    }

    /// <summary>Lets subclasses record extra state (services, files...) before anything changes.</summary>
    protected virtual void OnBeforeApply(TweakSnapshot snapshot) { }

    /// <summary>Runs after the registry values are written. Return text to show the user.</summary>
    protected virtual string? OnApplied(TweakSnapshot snapshot) => null;

    /// <summary>Runs during Undo, after registry values are restored. Return text to show the user.</summary>
    protected virtual string? OnUndoing(TweakSnapshot snapshot) => null;

    private static bool IsFor(RegistrySnapshotEntry entry, RegistryEdit edit) =>
        entry.Hive == edit.Hive
        && string.Equals(entry.SubKey, edit.SubKey, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.Name, edit.Name, StringComparison.OrdinalIgnoreCase);

    private RegistrySnapshotEntry Capture(RegistryEdit edit)
    {
        var keyExisted = Ctx.Registry.KeyExists(edit.Hive, edit.SubKey);
        var value = keyExisted ? Ctx.Registry.GetValue(edit.Hive, edit.SubKey, edit.Name) : null;
        return new RegistrySnapshotEntry
        {
            Hive = edit.Hive,
            SubKey = edit.SubKey,
            Name = edit.Name,
            KeyExisted = keyExisted,
            ValueExisted = value is not null,
            Kind = value?.Kind ?? edit.Value.Kind,
            Text = value is { Kind: RegKind.String } s ? (string)s.Data : null,
            Number = value is { Kind: RegKind.DWord } d ? (int)d.Data : 0,
        };
    }
}
