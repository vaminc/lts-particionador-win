using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace LtsParticionadorWin.App;

/// <summary>
/// Aplica o tema claro ou escuro substituindo as escovas da Application.Resources. Todos os
/// elementos da interface usam DynamicResource para essas chaves, então a troca é imediata.
/// </summary>
public static class ThemeManager
{
    public static bool IsDark { get; private set; }

    /// <summary>Disparado depois que as escovas do tema foram substituídas.</summary>
    public static event Action? ThemeChanged;

    private static readonly IReadOnlyDictionary<string, string> LightColors = new Dictionary<string, string>
    {
        ["WindowBackground"] = "#F2F5F9",
        ["HeaderBackground"] = "#FFFFFF",
        ["CardBackground"] = "#FFFFFF",
        ["CardBorder"] = "#E1E7F0",
        ["Divider"] = "#E7ECF3",
        ["TextPrimary"] = "#182230",
        ["TextSecondary"] = "#5C6B7E",
        ["Accent"] = "#2F6FED",
        ["AccentHover"] = "#255BCC",
        ["AccentSoft"] = "#E8F0FE",
        ["OnAccent"] = "#FFFFFF",
        ["Danger"] = "#D64545",
        ["DangerHover"] = "#B93636",
        ["DangerSoft"] = "#FCEBEB",
        ["Success"] = "#1F9254",
        ["SuccessSoft"] = "#E7F6EE",
        ["RowHover"] = "#F3F6FB",
        ["RowSelected"] = "#E8F0FE",
        ["ButtonBackground"] = "#FFFFFF",
        ["ListHoverBorder"] = "#B9CCEF",
        ["ListHoverBackground"] = "#F8FAFE",
        ["InputBackground"] = "#FFFFFF",
        ["InputBorder"] = "#CBD5E1",
        ["TableHeaderBackground"] = "#F6F8FB",
        ["LogBackground"] = "#F8FAFC",
        ["ProgressTrack"] = "#E3EAF5",
        ["ScrollThumb"] = "#C3CEDD",
        ["MapFreeFill"] = "#DFF6DD",
        ["MapFreeAccent"] = "#2EA043",
        ["MapBasicFill"] = "#C9E2FB",
        ["MapBasicAccent"] = "#2F80ED",
        ["MapEfiFill"] = "#FFE8C7",
        ["MapEfiAccent"] = "#F39C12",
        ["MapReservedFill"] = "#E9DDF7",
        ["MapReservedAccent"] = "#8E44AD",
        ["MapRecoveryFill"] = "#CFF3EE",
        ["MapRecoveryAccent"] = "#16A085",
        ["MapOtherFill"] = "#FDE2E2",
        ["MapOtherAccent"] = "#E74C3C",
        ["MapText"] = "#182230",
        ["MapDetailText"] = "#4A5768",
        ["MapUsedOverlay"] = "#60FFFFFF",
        ["BadgeMbrBg"] = "#E8F0FE",
        ["BadgeMbrFg"] = "#2F6FED",
        ["BadgeGptBg"] = "#E7F6EE",
        ["BadgeGptFg"] = "#1F9254",
        ["BadgeRawBg"] = "#FDE2E2",
        ["BadgeRawFg"] = "#D64545",
    };

    private static readonly IReadOnlyDictionary<string, string> DarkColors = new Dictionary<string, string>
    {
        ["WindowBackground"] = "#0F141B",
        ["HeaderBackground"] = "#151C26",
        ["CardBackground"] = "#161D27",
        ["CardBorder"] = "#2A3444",
        ["Divider"] = "#232C3A",
        ["TextPrimary"] = "#E6EDF5",
        ["TextSecondary"] = "#93A3B8",
        ["Accent"] = "#4C8DFF",
        ["AccentHover"] = "#3A78EB",
        ["AccentSoft"] = "#1C2E4D",
        ["OnAccent"] = "#FFFFFF",
        ["Danger"] = "#F06464",
        ["DangerHover"] = "#D94F4F",
        ["DangerSoft"] = "#3A1E22",
        ["Success"] = "#3FBF7F",
        ["SuccessSoft"] = "#123326",
        ["RowHover"] = "#1C2634",
        ["RowSelected"] = "#1D3357",
        ["ButtonBackground"] = "#1E2836",
        ["ListHoverBorder"] = "#3A5A8C",
        ["ListHoverBackground"] = "#1A2330",
        ["InputBackground"] = "#111821",
        ["InputBorder"] = "#334155",
        ["TableHeaderBackground"] = "#1B2431",
        ["LogBackground"] = "#111821",
        ["ProgressTrack"] = "#2A3444",
        ["ScrollThumb"] = "#3D4B5F",
        ["MapFreeFill"] = "#173524",
        ["MapFreeAccent"] = "#35C26A",
        ["MapBasicFill"] = "#1B3358",
        ["MapBasicAccent"] = "#5B9BFF",
        ["MapEfiFill"] = "#40321A",
        ["MapEfiAccent"] = "#F5A623",
        ["MapReservedFill"] = "#32234A",
        ["MapReservedAccent"] = "#B07CE8",
        ["MapRecoveryFill"] = "#113B36",
        ["MapRecoveryAccent"] = "#2EC4B6",
        ["MapOtherFill"] = "#432227",
        ["MapOtherAccent"] = "#F06464",
        ["MapText"] = "#E6EDF5",
        ["MapDetailText"] = "#A7B6C9",
        ["MapUsedOverlay"] = "#38FFFFFF",
        ["BadgeMbrBg"] = "#1C2E4D",
        ["BadgeMbrFg"] = "#7FB0FF",
        ["BadgeGptBg"] = "#123326",
        ["BadgeGptFg"] = "#4FD08C",
        ["BadgeRawBg"] = "#3A1E22",
        ["BadgeRawFg"] = "#F58B8B",
    };

    private static string SettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LtsParticionadorWin", "theme.txt");

    /// <summary>Resolve o tema inicial: argumento --theme &gt; preferência salva &gt; escuro (padrão).</summary>
    public static bool ResolveInitial(string? themeArgument)
    {
        if (!string.IsNullOrWhiteSpace(themeArgument))
        {
            switch (themeArgument.Trim().ToLowerInvariant())
            {
                case "dark":
                case "escuro":
                    return true;
                case "light":
                case "claro":
                    return false;
                case "system":
                case "sistema":
                    return IsSystemDark();
            }
        }
        try
        {
            if (File.Exists(SettingsFile))
            {
                string saved = File.ReadAllText(SettingsFile).Trim().ToLowerInvariant();
                if (saved == "dark") return true;
                if (saved == "light") return false;
            }
        }
        catch
        {
            // preferência ilegível: usa o tema padrão
        }
        return true;
    }

    public static bool IsSystemDark()
    {
        try
        {
            object? value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
            if (value is int i) return i == 0;
        }
        catch
        {
            // usa o padrão claro
        }
        return false;
    }

    public static void Apply(bool dark, bool persist = false)
    {
        IsDark = dark;
        var palette = dark ? DarkColors : LightColors;
        var resources = Application.Current?.Resources;
        if (resources is not null)
        {
            foreach (var pair in palette)
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(pair.Value));
                resources[pair.Key] = brush;
            }
        }
        if (persist)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
                File.WriteAllText(SettingsFile, dark ? "dark" : "light");
            }
            catch
            {
                // não conseguir salvar a preferência não deve impedir a troca de tema
            }
        }
        ThemeChanged?.Invoke();
    }

    public static void Toggle() => Apply(!IsDark, persist: true);

    /// <summary>Pede ao DWM o título escuro (Windows 10 2004+) conforme o tema atual.</summary>
    public static void ApplyWindowChrome(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int value = IsDark ? 1 : 0;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE; 19 era o atributo em builds antigas do Windows 10.
            if (DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref value, sizeof(int));
        }
        catch
        {
            // apenas cosmético
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
