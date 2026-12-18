namespace NetworkAnalyzer;

/// <summary>The global "mark a lag" shortcut as it is written in the settings ("Ctrl+Alt+L"): parsed into what RegisterHotKey wants.
/// Kept here, away from the window project, so that it can be tested.</summary>
public static class Hotkey
{
    public const string Default = "Ctrl+Alt+L";
    public const uint Alt = 0x1, Ctrl = 0x2, Shift = 0x4, Win = 0x8;

    /// <summary>"Ctrl+Alt+L", "shift+F9", "Win+Ctrl+5": at least one modifier (a bare letter would steal typing everywhere) and exactly one key
    /// (A-Z, 0-9, F1-F24). The key is a Windows virtual-key code. Empty text is not a shortcut (the feature is switched off): false.</summary>
    public static bool TryParse(string? text, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0; virtualKey = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        bool haveKey = false;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= Ctrl; continue;
                case "alt": modifiers |= Alt; continue;
                case "shift": modifiers |= Shift; continue;
                case "win" or "windows": modifiers |= Win; continue;
            }
            if (haveKey) return false;   // two keys
            uint vk;
            if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0])) vk = char.ToUpperInvariant(part[0]);   // VK_A..VK_Z and VK_0..VK_9 are the ASCII codes
            else if (part.Length is 2 or 3 && (part[0] is 'F' or 'f') && int.TryParse(part.AsSpan(1), out var n) && n is >= 1 and <= 24) vk = (uint)(0x70 + n - 1);
            else return false;
            virtualKey = vk; haveKey = true;
        }
        return haveKey && modifiers != 0;
    }

    /// <summary>The same shortcut in one canonical spelling ("ctrl+alt+l" becomes "Ctrl+Alt+L"), or null when the text is not a valid one.</summary>
    public static string? Normalize(string? text)
    {
        if (!TryParse(text, out var m, out var vk)) return null;
        var parts = new List<string>();
        if ((m & Ctrl) != 0) parts.Add("Ctrl");
        if ((m & Alt) != 0) parts.Add("Alt");
        if ((m & Shift) != 0) parts.Add("Shift");
        if ((m & Win) != 0) parts.Add("Win");
        parts.Add(vk >= 0x70 ? $"F{vk - 0x70 + 1}" : ((char)vk).ToString());
        return string.Join('+', parts);
    }
}
