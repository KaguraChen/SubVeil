using System.IO;
using System.Text.Json;

namespace SubVeil.Core;

public enum MaskStyle
{
    LiveBlur = 0,
    SolidDark = 1,
    DebugBox = 2,
}

public enum PeekKeyOption
{
    Alt = 0,
    RightAlt = 1,
    Backtick = 2,
    F8 = 3,
    MiddleMouse = 4,
    Disabled = 5,
}

public sealed class AppSettings
{
    public string ModelPath { get; set; } = string.Empty;
    public int DetectFps { get; set; } = 15;
    public bool UseGpu { get; set; } = true;
    public double RoiBottomPercent { get; set; } = 35.0;
    public double ConfidenceThreshold { get; set; } = 0.35;
    public MaskStyle MaskStyle { get; set; } = MaskStyle.LiveBlur;
    public double MaskOpacity { get; set; } = 0.94;
    public double CornerRadius { get; set; } = 8.0;
    public int BlurRadius { get; set; } = 22;
    public string MaskColorHex { get; set; } = "#14161D";
    public bool ProtectForeignSubtitles { get; set; } = true;
    public bool ProgressiveLookahead { get; set; } = true;
    public PeekKeyOption PeekKey { get; set; } = PeekKeyOption.Alt;
    public bool MinimizeToTray { get; set; } = true;
    public string FfmpegDir { get; set; } = string.Empty;

    private static string SettingsFilePath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SubVeil"
            );
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            string path = SettingsFilePath;
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
                if (loaded != null)
                {
                    loaded.ResolveDefaultModelIfMissing();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config
        }

        var defaults = new AppSettings();
        defaults.ResolveDefaultModelIfMissing();
        return defaults;
    }

    public void Save()
    {
        try
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(this, opts));
        }
        catch
        {
            // Non-fatal
        }
    }

    public void ResolveDefaultModelIfMissing()
    {
        if (!string.IsNullOrWhiteSpace(ModelPath) && File.Exists(ModelPath))
            return;

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "best.onnx"),
            Path.Combine(baseDir, "subveil.onnx"),
            Path.Combine(baseDir, "weights", "best.onnx"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "weights", "best.onnx")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "weights", "best.onnx")),
            Path.Combine(Environment.CurrentDirectory, "best.onnx"),
            Path.Combine(Environment.CurrentDirectory, "weights", "best.onnx"),
        };

        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                ModelPath = c;
                return;
            }
        }
    }

    public int GetPeekVirtualKey() => PeekKey switch
    {
        PeekKeyOption.Alt => NativeMethods.VK_MENU,
        PeekKeyOption.RightAlt => NativeMethods.VK_RMENU,
        PeekKeyOption.Backtick => NativeMethods.VK_OEM_3,
        PeekKeyOption.F8 => NativeMethods.VK_F8,
        PeekKeyOption.MiddleMouse => NativeMethods.VK_MBUTTON,
        _ => 0,
    };
}
