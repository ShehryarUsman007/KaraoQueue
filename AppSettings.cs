using Windows.UI;

namespace Singer_Selector;

/// <summary>
/// The settings the user can change in the Options menu (colours, text sizes, the Shuffle button)
/// plus where the window was last closed.
/// Colours have editable R, G, B and alpha (A, transparency); only the gradient's alpha is fixed.
/// Saved next to the singers file as settings.txt so they survive restarts.
/// </summary>
public class AppSettings
{
    //default alpha values (0 = invisible, 255 = solid); the gradient's is fixed
    public const byte ButtonTextAlpha = 255;
    public const byte GradientAlpha = 255;
    public const byte HighlightAlpha = 140;     //see-through so the gradient shows behind the highlight
    public const byte NameTextAlpha = 255;
    public const byte NextRoundTextAlpha = 153;  //60% see-through, close to the highlight's 140

    //text size limits for the + / - buttons in Options
    public const int MinButtonFontSize = 14;
    public const int MaxButtonFontSize = 40;
    public const int MinNameFontSize = 14;
    public const int MaxNameFontSize = 48;
    public const int FontSizeStep = 2;

    //editable colours (defaults match the original design)
    public Color ButtonText = Color.FromArgb(ButtonTextAlpha, 247, 236, 8);
    public Color Gradient = Color.FromArgb(GradientAlpha, 255, 0, 0);
    public Color Highlight = Color.FromArgb(HighlightAlpha, 247, 236, 8);
    public Color NameText = Color.FromArgb(NameTextAlpha, 255, 255, 255);          //names in this round
    public Color NextRoundText = Color.FromArgb(NextRoundTextAlpha, 247, 236, 8);  //names waiting for the next round (same yellow as the highlight)

    //editable text sizes
    public int ButtonFontSize = 26;
    public int NameFontSize = 22;

    //whether the Add menu has a Shuffle button (the first add of the night always shuffles)
    public bool ShowShuffle = false;

    //Linux: whether to offer to install the presentation remote permission (off after "Don't ask again")
    public bool AskRemotePermission = true;

    //where the window was when the app was last closed (screen pixels, top-left corner); null = never saved
    public int? WindowX;
    public int? WindowY;

    private readonly string _fileName;

    public AppSettings(string fileName)
    {
        _fileName = fileName;
        Load();
    }

    /// <summary>Read saved settings. Missing or broken lines keep their default value.</summary>
    private void Load()
    {
        if (!File.Exists(_fileName)) return;

        foreach (string line in File.ReadAllLines(_fileName))
        {
            //format:  Name=R,G,B   or   Name=size   or   Name=true/false   or   WindowPosition=x,y
            string[] parts = line.Split('=');
            if (parts.Length != 2) continue;
            string key = parts[0].Trim();

            //window position: two numbers (can be negative on a screen left of / above the main one)
            if (key == "WindowPosition")
            {
                string[] xy = parts[1].Split(',');
                if (xy.Length == 2 && int.TryParse(xy[0], out int x) && int.TryParse(xy[1], out int y))
                {
                    WindowX = x;
                    WindowY = y;
                }
                continue;
            }

            //on/off settings
            if (bool.TryParse(parts[1], out bool on))
            {
                if (key == "ShowShuffle") ShowShuffle = on;
                else if (key == "AskRemotePermission") AskRemotePermission = on;
                continue;
            }

            //text sizes: one number, kept within the limits
            if (int.TryParse(parts[1], out int size))
            {
                switch (key)
                {
                    case "ButtonFontSize": ButtonFontSize = Math.Clamp(size, MinButtonFontSize, MaxButtonFontSize); break;
                    case "NameFontSize":   NameFontSize   = Math.Clamp(size, MinNameFontSize, MaxNameFontSize);     break;
                }
                continue;
            }

            //colours: R,G,B or R,G,B,A (0-255 each); without A the colour keeps its current alpha
            string[] rgba = parts[1].Split(',');
            if (rgba.Length < 3 || rgba.Length > 4
                || !byte.TryParse(rgba[0], out byte r)
                || !byte.TryParse(rgba[1], out byte g)
                || !byte.TryParse(rgba[2], out byte b))
            {
                continue;
            }
            byte? a = rgba.Length == 4 && byte.TryParse(rgba[3], out byte parsedA) ? parsedA : null;

            switch (key)
            {
                case "ButtonText":    ButtonText    = Color.FromArgb(a ?? ButtonText.A, r, g, b);    break;
                case "Gradient":      Gradient      = Color.FromArgb(GradientAlpha, r, g, b);        break;
                case "Highlight":     Highlight     = Color.FromArgb(a ?? Highlight.A, r, g, b);     break;
                case "NameText":      NameText      = Color.FromArgb(a ?? NameText.A, r, g, b);      break;
                case "NextRoundText": NextRoundText = Color.FromArgb(a ?? NextRoundText.A, r, g, b); break;
            }
        }
    }

    /// <summary>Write the current settings to settings.txt.</summary>
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_fileName)!);
        List<string> lines = new List<string>
        {
            $"ButtonText={ButtonText.R},{ButtonText.G},{ButtonText.B},{ButtonText.A}",
            $"Gradient={Gradient.R},{Gradient.G},{Gradient.B}",
            $"Highlight={Highlight.R},{Highlight.G},{Highlight.B},{Highlight.A}",
            $"NameText={NameText.R},{NameText.G},{NameText.B},{NameText.A}",
            $"NextRoundText={NextRoundText.R},{NextRoundText.G},{NextRoundText.B},{NextRoundText.A}",
            $"ButtonFontSize={ButtonFontSize}",
            $"NameFontSize={NameFontSize}",
            $"ShowShuffle={ShowShuffle}",
            $"AskRemotePermission={AskRemotePermission}",
        };
        if (WindowX is int x && WindowY is int y)
        {
            lines.Add($"WindowPosition={x},{y}");
        }
        File.WriteAllLines(_fileName, lines);
    }
}
