using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipVault.Core.Vault;

public enum ItemKind
{
    Text = 1,
    Link = 2,
    Image = 3,
    File = 4,
    Video = 5,
    Note = 6,
}

public enum Tab
{
    All = 0,
    Text = 1,
    Images = 2,
    Videos = 3,
    Files = 4,
    Notes = 5,
}

public enum ImageFormat
{
    Dib = 1,
    Png = 2,
}

public enum SecretKind
{
    None = 0,
    Password = 1,
    Token = 2,
    ApiKey = 3,
    Card = 4,
    Iban = 5,
}

public enum IngestStatus
{
    Stored = 0,
    Duplicate = 1,
    Filtered = 2,
    ExcludedApp = 3,
    CategoryDisabled = 4,
    TooLarge = 5,
    Empty = 6,
}

public readonly record struct IngestResult(IngestStatus Status, SecretKind Secret, long Id);

public sealed record ItemSummary(
    long Id,
    ItemKind Kind,
    long CreatedMs,
    long LastUsedMs,
    bool Pinned,
    string? SourceApp,
    string? Title,
    string Preview,
    bool HasThumb,
    uint Width,
    uint Height,
    ulong SizeBytes,
    uint FileCount);

public sealed record ItemPage(IReadOnlyList<ItemSummary> Items, ulong Total);

public sealed class CaptureSettings
{
    public bool Text { get; set; } = true;
    public bool Links { get; set; } = true;
    public bool Images { get; set; } = true;
    public bool Files { get; set; } = true;
    public bool Videos { get; set; } = true;
}

public sealed class FilterSettings
{
    public bool Passwords { get; set; } = true;
    public bool Tokens { get; set; } = true;
    public bool ApiKeys { get; set; } = true;
    public bool Cards { get; set; } = true;
    public bool Ibans { get; set; } = true;
}

public sealed class RetentionSettings
{
    public uint TextDays { get; set; } = 30;
    public uint LinkDays { get; set; } = 30;
    public uint ImageDays { get; set; } = 7;
    public uint FileDays { get; set; } = 30;
    public uint VideoDays { get; set; } = 30;
    public uint MaxItems { get; set; } = 10_000;
    public ulong MaxBytes { get; set; } = 1UL << 30;
}

/// <summary>Mirror of the Rust <c>Settings</c>; Rust normalises and stores it encrypted.</summary>
public sealed class Settings
{
    public CaptureSettings Capture { get; set; } = new();
    public FilterSettings Filters { get; set; } = new();
    public RetentionSettings Retention { get; set; } = new();
    public List<string> ExcludedApps { get; set; } = [];
    public ulong MaxImageBytes { get; set; } = 20UL << 20;
    public bool StartWithWindows { get; set; } = true;
    public string Theme { get; set; } = "system";
    public string Hotkey { get; set; } = "Win+V";
    public bool Paused { get; set; }
    public bool DisableWindowsHistory { get; set; } = true;

    public Settings Clone() =>
        JsonSerializer.Deserialize(JsonSerializer.Serialize(this, VaultJson.Default.Settings), VaultJson.Default.Settings)!;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ItemPage))]
[JsonSerializable(typeof(Settings))]
internal sealed partial class VaultJson : JsonSerializerContext;
