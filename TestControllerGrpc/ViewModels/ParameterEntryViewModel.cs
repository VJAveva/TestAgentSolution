using CommunityToolkit.Mvvm.ComponentModel;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.ViewModels;

/// <summary>
/// Represents a single key-value parameter entry from an Initialize parameter file.
/// Displayed as an editable row in the Initialize node's property panel.
/// </summary>
public sealed partial class ParameterEntryViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSecret), nameof(IsMasked), nameof(DisplayValue))]
    private string _key = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayValue))]
    private string _value = "";

    [ObservableProperty] private bool _isNew;

    /// <summary>Set only through <see cref="ParameterGridSecrets.Apply"/>, which checks the caller is an administrator.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMasked), nameof(DisplayValue))]
    private bool _isRevealed;

    /// <summary>Password, Secret, Token, Pwd (and the other credential markers) in the key name.</summary>
    public bool IsSecret => TokenDisplay.IsSecret(Key);

    public bool IsMasked => IsSecret && !IsRevealed;

    /// <summary>What the grid cell shows. An empty secret stays visibly empty.</summary>
    public string DisplayValue => IsMasked && Value.Length > 0 ? TokenDisplay.Mask : Value;

    // A value typed into the grid is not known to the redactor until the file is reloaded; register it now.
    partial void OnValueChanged(string value)
    {
        if (IsSecret) SecurityRedactor.RegisterSecretValue(value);
    }

    partial void OnKeyChanged(string value)
    {
        if (IsSecret) SecurityRedactor.RegisterSecretValue(Value);
    }

    /// <summary>Key and value as loaded from disk; null for a row added in the grid.</summary>
    public string? OriginalKey { get; set; }
    public string? OriginalValue { get; set; }

    /// <summary>Section the value was resolved from, so a save writes it back to the same place.</summary>
    public ParameterLayer Layer { get; set; } = ParameterLayer.Global;

    public string LayerLabel => Layer switch
    {
        ParameterLayer.Profile => "Profile",
        ParameterLayer.Pipeline => "Pipeline",
        ParameterLayer.GlobalVariables => "GlobalVariables.json",
        _ => "Global",
    };

    public bool IsChanged => OriginalKey is null
        || !string.Equals(Key, OriginalKey, StringComparison.Ordinal)
        || !string.Equals(Value, OriginalValue, StringComparison.Ordinal);
}

/// <summary>Turns Parameters-grid changes into edits for <see cref="ParameterFileWriter"/>.</summary>
public static class ParameterGridEdits
{
    public static IReadOnlyList<ParameterEdit> Compute(
        IEnumerable<ParameterEntryViewModel> rows,
        IEnumerable<ParameterEntryViewModel> removed,
        string? profile)
    {
        var edits = new List<ParameterEdit>();

        foreach (var row in removed.Where(r => r.OriginalKey is not null))
            edits.Add(new ParameterEdit(row.OriginalKey!, null, row.Layer));

        foreach (var row in rows.Where(r => r.IsChanged && !string.IsNullOrWhiteSpace(r.Key)))
        {
            if (row.OriginalKey is null)
            {
                // A new key goes to the narrowest section shown in the grid header: the selected profile.
                var layer = string.IsNullOrWhiteSpace(profile) ? ParameterLayer.Global : ParameterLayer.Profile;
                edits.Add(new ParameterEdit(row.Key.Trim(), row.Value, layer));
                continue;
            }

            if (!string.Equals(row.Key, row.OriginalKey, StringComparison.Ordinal))
                edits.Add(new ParameterEdit(row.OriginalKey, null, row.Layer));
            edits.Add(new ParameterEdit(row.Key.Trim(), row.Value, row.Layer));
        }

        return edits;
    }

    public static bool HasChanges(
        IEnumerable<ParameterEntryViewModel> rows, IEnumerable<ParameterEntryViewModel> removed) =>
        removed.Any(r => r.OriginalKey is not null) || rows.Any(r => r.IsChanged && !string.IsNullOrWhiteSpace(r.Key));
}

/// <summary>The grid's "Show secrets" toggle: administrators only, and everything masked again otherwise.</summary>
public static class ParameterGridSecrets
{
    /// <summary>Reveals or masks every row; returns the state actually applied (never revealed for a non-admin).</summary>
    public static bool Apply(IEnumerable<ParameterEntryViewModel> rows, bool reveal, bool isAdministrator)
    {
        var applied = reveal && isAdministrator;
        foreach (var row in rows) row.IsRevealed = applied;
        return applied;
    }
}
