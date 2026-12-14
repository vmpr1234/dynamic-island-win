using System.Text.Json;
using System.Text.Json.Nodes;
using Windows.Security.Credentials;

namespace app_one;

/// <summary>
/// User settings. Sizes/model live in %LOCALAPPDATA%\app-one\settings.json;
/// the API key is kept in Windows Credential Manager (PasswordVault), never in the file.
/// </summary>
public sealed class AppSettings
{
    private const string VaultResource = "app-one";
    private const string VaultUser = "anthropic-api-key";

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "app-one", "settings.json");

    public static AppSettings Current { get; } = Load();

    /// <summary>Raised after Save() so open windows can re-apply sizes.</summary>
    public static event Action? Changed;

    // Body width/height in pixels (the curved flares are added on top of the width).
    public int CollapsedWidth { get; set; } = 440;
    public int CollapsedHeight { get; set; } = 30;
    public int ExpandedWidth { get; set; } = 620;
    public int ExpandedHeight { get; set; } = 130;

    /// <summary>Where the island sits along the top edge: 0 = far left, 0.5 = centre, 1 = far right.</summary>
    public double HorizontalPosition { get; set; } = 0.5;

    public string Model { get; set; } = "claude-sonnet-5-5";
    public bool SpeakReplies { get; set; } = true;

    public string ApiKey
    {
        get
        {
            try
            {
                var cred = new PasswordVault().Retrieve(VaultResource, VaultUser);
                cred.RetrievePassword();
                return cred.Password;
            }
            catch { return ""; }   // nothing stored yet
        }
        set
        {
            var vault = new PasswordVault();
            try { vault.Remove(vault.Retrieve(VaultResource, VaultUser)); } catch { /* none stored */ }
            if (!string.IsNullOrWhiteSpace(value))
                vault.Add(new PasswordCredential(VaultResource, VaultUser, value.Trim()));
        }
    }

    private void Clamp()
    {
        CollapsedWidth = Math.Clamp(CollapsedWidth, 100, 1200);
        CollapsedHeight = Math.Clamp(CollapsedHeight, 4, 60);
        ExpandedWidth = Math.Clamp(ExpandedWidth, 200, 1600);
        ExpandedHeight = Math.Clamp(ExpandedHeight, 60, 600);
        HorizontalPosition = Math.Clamp(HorizontalPosition, 0, 1);
        if (string.IsNullOrWhiteSpace(Model)) Model = "claude-sonnet-5-5";
    }

    private static AppSettings Load()
    {
        var s = new AppSettings();
        try
        {
            if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject o)
            {
                s.CollapsedWidth = Int(o, "collapsedWidth", s.CollapsedWidth);
                s.CollapsedHeight = Int(o, "collapsedHeight", s.CollapsedHeight);
                s.ExpandedWidth = Int(o, "expandedWidth", s.ExpandedWidth);
                s.ExpandedHeight = Int(o, "expandedHeight", s.ExpandedHeight);
                s.HorizontalPosition = o["horizontalPosition"] is JsonNode hp && hp.GetValueKind() == JsonValueKind.Number
                    ? hp.GetValue<double>() : s.HorizontalPosition;
                s.Model = o["model"]?.GetValue<string>() ?? s.Model;
                s.SpeakReplies = o["speakReplies"]?.GetValue<bool>() ?? s.SpeakReplies;
            }
        }
        catch { /* corrupt file: fall back to defaults */ }
        s.Clamp();
        return s;
    }

    private static int Int(JsonObject o, string key, int fallback) =>
        o[key] is JsonNode n && n.GetValueKind() == JsonValueKind.Number ? n.GetValue<int>() : fallback;

    public void Save()
    {
        Clamp();
        var o = new JsonObject
        {
            ["collapsedWidth"] = CollapsedWidth,
            ["collapsedHeight"] = CollapsedHeight,
            ["expandedWidth"] = ExpandedWidth,
            ["expandedHeight"] = ExpandedHeight,
            ["horizontalPosition"] = HorizontalPosition,
            ["model"] = Model,
            ["speakReplies"] = SpeakReplies,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Changed?.Invoke();
    }
}
