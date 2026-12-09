using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.Text;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Uno.UI.Hosting;
using DBus = Tmds.DBus.Protocol;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace  Singer_Selector;



public class Program:Application
{
    //the UI is laid out at this size, then scaled as a whole to fit the window,
    //so it keeps the same proportions on HD, 1440p, 4K, etc.
    private const double DesignWidth = 440;
    private const double DesignHeight = 900;

    //space between the window edge and the buttons / names pane
    private const double LayoutPadding = 12;

    //Linux/macOS only report the full screen height, so leave room for the top bar / menu bar, dock and title bar
    private const double FullScreenFraction = 0.9;

    private Window? _window;
    private Selector _selector = null!;          //backend: singers + turn order
    private AppSettings _settings = null!;       //colours and text sizes from the Options menu

    private Grid _stage = null!;                 //holds the main layout grid + any open menu
    private GradientStop _gradientColor = null!; //the editable (bottom) colour of the background
    private StackPanel _namesPanel = null!;      //the list of names inside the scrollable pane
    private Border? _currentRow;                 //the highlighted (current singer's) row, null if nobody is current
    private readonly List<TransparentButton> _buttons = new List<TransparentButton>();
    private TransparentButton _nextButton = null!;   //shown pressed when the presentation remote is used
    private TransparentButton _prevButton = null!;

    //picture in the bottom-left corner, chosen with Options → Add/Change Image
    //largest picture size in pixels: about a button's shape (133 × 72 in the layout), big enough to stay sharp on 4K.
    //Smaller pictures are centred on a transparent canvas of this size, so they keep their relative size.
    private const int LogoWidth = 400;
    private const int LogoHeight = 225;
    private Image _logo = null!;
    private string LogoPath => Path.Combine(Path.GetDirectoryName(_selector.FileName)!, "logo.png");

    //display tracking: the window is resized when it's dragged onto a screen with a different height
    private DispatcherTimer _displayWatcher = null!;
    private int _sizedForHeight;                 //usable screen height the window was last sized for
    private PointInt32 _lastPosition;            //window position at the previous check

    //Linux/macOS: restoring the saved position happens in the first checks after the window appears
    //(the system places new windows itself, and ignores moves before that)
    private bool _restoreDone;
    private int _restoreTries;

    private class TransparentButton : Button
    {
        public TransparentButton(string label, Color textColor, double fontSize) : base()
        {
            this.DefaultStyleKey = typeof(Button);
            //the Viewbox shrinks the label only if it doesn't fit, so big text sizes never get cut off
            this.Content = new Viewbox()
            {
                StretchDirection = StretchDirection.DownOnly,
                Child = new TextBlock() { Text = label },
            };
            this.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            this.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
            this.HorizontalAlignment = HorizontalAlignment.Stretch;
            this.VerticalAlignment = VerticalAlignment.Stretch;
            this.BorderThickness = new Thickness(2);
            //the remote's Tab also reaches the window: it mustn't move a focus outline between the buttons
            this.IsTabStop = false;
            this.CornerRadius = new CornerRadius(8);
            this.FontSize = fontSize;
            SetTextColor(textColor);
        }

        /// <summary>Change the button's text colour (also while hovered/pressed).</summary>
        public void SetTextColor(Color color)
        {
            SolidColorBrush brush = new SolidColorBrush(color);
            this.Foreground = brush;

            //the default button style swaps the text colour on hover/press; keep ours instead
            this.Resources["ButtonForegroundPointerOver"] = brush;
            this.Resources["ButtonForegroundPressed"] = brush;
        }
    }

    public Program()
    {
        //dark theme so menus and check boxes match the dark background
        this.RequestedTheme = ApplicationTheme.Dark;
    }

    [STAThread]
    public static void Main(string[] args)
    {
        UnoPlatformHostBuilder.Create()
            .App(() => new Program())
            .UseX11().UseMacOS().UseWin32()     //Linux, MacOS, Windows
            .Build()
            .Run();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());

        //singers file + settings live in %AppData%\KaraoQueue
        _selector = new Selector(Selector.DefaultFileName());
        _settings = new AppSettings(Path.Combine(Path.GetDirectoryName(_selector.FileName)!, "settings.txt"));

        _window = new Window();
        _window.Title = "KaraoQueue";

        AppWindow appWindow = _window.AppWindow;
        appWindow.Title = "KaraoQueue";
        if (OperatingSystem.IsWindows())
        {
            RestorePosition(appWindow);     //back where it was last closed (first, so it's sized for that screen)
        }
        FitToDisplay(appWindow);


        //restrict sizing of window
        if (_window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
        }

        _window.Content = BuildUi();
        //Tab is the remote's "tick" button; it shouldn't also move the focus between the app's buttons
        _window.Content.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Tab) e.Handled = true;
        };
        RefreshNames();
        LoadLogo();
        _window.Activate();
        SetWindowIcon(appWindow);       //after Activate: on Linux the window only exists from here
        //stay above other windows, even when another app has focus.
        //Set once the window is really on screen: on Linux it has no effect before that.
        bool onTopSet = false;
        _window.Activated += (_, _) =>
        {
            if (onTopSet || appWindow.Presenter is not OverlappedPresenter shownPresenter) return;
            shownPresenter.IsAlwaysOnTop = true;
            onTopSet = true;
        };

        //remember where the window was when the app is closed
        _window.Closed += (_, _) => SavePosition(appWindow);

        //twice a second, check whether the window was dragged onto a different screen
        _lastPosition = appWindow.Position;
        _displayWatcher = new DispatcherTimer() { Interval = TimeSpan.FromMilliseconds(500) };
        _displayWatcher.Tick += (_, _) => CheckDisplay(appWindow);
        _displayWatcher.Start();

        StartPresenterKeys();
    }

    /// <summary>Next button / presenter Page Down: move to the next singer.</summary>
    private void NextSinger()
    {
        _selector.Next();
        RefreshNames();
        ScrollToCurrent();
    }

    /// <summary>Previous button / presenter Page Up: move back to the previous singer.</summary>
    private void PreviousSinger()
    {
        _selector.Previous();
        RefreshNames();
        ScrollToCurrent();
    }

    /// <summary>
    /// Title bar / taskbar icon. The icon files are copied next to the program when it's built
    /// (Windows uses the .ico, Linux and macOS the .png).
    /// </summary>
    private static void SetWindowIcon(AppWindow appWindow)
    {
        string icon = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "icon.ico" : "icon.png");
        if (File.Exists(icon))
        {
            appWindow.SetIcon(icon);
        }
    }

    // ---------- window size + display tracking ----------

    /// <summary>
    /// Usable height of the screen the window is on, in real pixels.
    /// Windows: the screen minus the taskbar, and that area itself (so the window can be moved inside it).
    /// Linux/macOS: 90% of the full screen height (no work area available); no area.
    /// </summary>
    private static (int height, Rect? workArea) GetDisplay(AppWindow appWindow)
    {
        if (OperatingSystem.IsWindows())
        {
            //the screen containing the middle of the window
            PointInt32 pos = appWindow.Position;
            SizeInt32 size = appWindow.Size;
            IntPtr monitor = MonitorFromPoint(new WinPoint { X = pos.X + size.Width / 2, Y = pos.Y + size.Height / 2 },
                                              MonitorDefaultToNearest);

            MonitorInfo info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                return (info.WorkArea.Bottom - info.WorkArea.Top, info.WorkArea);
            }
        }

        //Uno's build check says this isn't implemented, but the desktop runtime does return it
#pragma warning disable Uno0001
        ulong fullHeight = Windows.Graphics.Display.DisplayInformation.GetForCurrentView().ScreenHeightInRawPixels;
#pragma warning restore Uno0001
        return ((int)(fullHeight * FullScreenFraction), null);
    }

    /// <summary>
    /// Make the window as tall as the usable screen, keeping the 800:900 shape.
    /// The layout inside is in a Viewbox, so everything scales with the window.
    /// </summary>
    private void FitToDisplay(AppWindow appWindow)
    {
        (int height, Rect? workArea) = GetDisplay(appWindow);
        if (height <= 0)
        {
            height = (int)DesignHeight;     //screen size unknown: use the design size
        }

        _sizedForHeight = height;
        int width = (int)(height * DesignWidth / DesignHeight);
        appWindow.Resize(new SizeInt32(width, height));

        //Windows: line the window up with the top of the screen, fully on it
        if (workArea is Rect area)
        {
            int x = Math.Clamp(appWindow.Position.X, area.Left, Math.Max(area.Left, area.Right - width));
            appWindow.Move(new PointInt32(x, area.Top));
        }
    }

    /// <summary>
    /// Windows: move the window to where it was when the app was last closed, if that spot is still on a screen
    /// (e.g. not on a monitor that has since been unplugged). Otherwise the system places it as usual.
    /// </summary>
    private void RestorePosition(AppWindow appWindow)
    {
        if (_settings.WindowX is not int x || _settings.WindowY is not int y) return;

        //Windows: check a point just inside the window's top-left is on a connected screen
        if (OperatingSystem.IsWindows()
            && MonitorFromPoint(new WinPoint { X = x + 50, Y = y + 50 }, MonitorDefaultToNull) == IntPtr.Zero)
        {
            return;
        }

        appWindow.Move(new PointInt32(x, y));
    }

    /// <summary>
    /// Linux/macOS version of RestorePosition, run by the twice-a-second check until it's done:
    /// move to the saved spot, then look where the window landed on the next check.
    /// - Off by a little (the title bar / frame: moving and reading the position measure slightly different
    ///   corners there): move once more to make up for it, so the window doesn't creep every time it's reopened.
    /// - Off by a lot: the system was still placing the new window and overrode the move, so move again
    ///   (a few tries at most).
    /// </summary>
    private void RestorePositionLater(AppWindow appWindow)
    {
        const int FrameSlack = 100;     //largest title bar / frame difference expected, in pixels
        const int MaxTries = 4;

        if (_settings.WindowX is not int x || _settings.WindowY is not int y || _restoreTries >= MaxTries)
        {
            _restoreDone = true;
            return;
        }

        if (_restoreTries == 0)
        {
            appWindow.Move(new PointInt32(x, y));
            _restoreTries++;
            return;
        }

        PointInt32 landed = appWindow.Position;
        int offsetX = landed.X - x;
        int offsetY = landed.Y - y;
        if (Math.Abs(offsetX) > FrameSlack || Math.Abs(offsetY) > FrameSlack)
        {
            appWindow.Move(new PointInt32(x, y));       //overridden by the system: try again
            _restoreTries++;
            return;
        }

        if (offsetX != 0 || offsetY != 0)
        {
            appWindow.Move(new PointInt32(x - offsetX, y - offsetY));
        }
        _restoreDone = true;
    }

    /// <summary>Save the window's current position to settings.txt (called when the app closes).</summary>
    private void SavePosition(AppWindow appWindow)
    {
        _settings.WindowX = appWindow.Position.X;
        _settings.WindowY = appWindow.Position.Y;
        try
        {
            _settings.Save();
        }
        catch (Exception)
        {
            //not worth an error message while closing; it just opens in the default spot next time
        }
    }

    /// <summary>
    /// Runs twice a second. Once the window has stopped moving, re-fit it if the screen it's on
    /// has a different height than the one it was sized for (e.g. dragged from a 1080p to a 4K screen).
    /// </summary>
    private void CheckDisplay(AppWindow appWindow)
    {
        if (!OperatingSystem.IsWindows() && !_restoreDone)
        {
            RestorePositionLater(appWindow);
            _lastPosition = appWindow.Position;     //our own moves aren't a drag
            return;
        }

        PointInt32 position = appWindow.Position;
        bool stillMoving = position.X != _lastPosition.X || position.Y != _lastPosition.Y;
        _lastPosition = position;
        if (stillMoving) return;        //wait until the drag is finished

        (int height, _) = GetDisplay(appWindow);
        if (height > 0 && Math.Abs(height - _sizedForHeight) > 2)
        {
            FitToDisplay(appWindow);
            _lastPosition = appWindow.Position;     //our own move isn't a drag
        }
    }

    // ---------- Windows screen info ----------

    //rectangle used by GetMonitorInfo
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    //point used by MonitorFromPoint
    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X, Y; }

    //screen size info: whole screen and the part not covered by the taskbar
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Screen; public Rect WorkArea; public uint Flags; }

    private const uint MonitorDefaultToNull = 0;        //no screen at that point → returns zero
    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(WinPoint point, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    // ---------- main screen ----------

    private UIElement BuildUi()
    {
        Grid g = new Grid()
        {
            Padding = new Thickness(LayoutPadding),
            RowSpacing = 8,
            ColumnSpacing = 8,

        };

        //11 rows, 9 columns (each button is 3 columns wide)
        for (int x = 0; x < 11; x++)
        {
            g.RowDefinitions.Add(new RowDefinition{ Height = new GridLength(1, GridUnitType.Star) });
        }
        for (int x = 0; x < 9; x++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition{ Width = new GridLength(1, GridUnitType.Star) });
        }

        List<UIElement> elements = new List<UIElement>();

        TransparentButton addUser = new TransparentButton("Add", _settings.ButtonText, _settings.ButtonFontSize);
        Grid.SetRow(addUser, 0);
        Grid.SetColumn(addUser, 6);
        Grid.SetColumnSpan(addUser, 3);
        addUser.Click += (_, _) => OpenAddMenu();
        elements.Add(addUser);

        TransparentButton removeUser = new TransparentButton("Remove", _settings.ButtonText, _settings.ButtonFontSize);
        Grid.SetRow(removeUser, 0);
        Grid.SetColumn(removeUser, 3);
        Grid.SetColumnSpan(removeUser, 3);
        removeUser.Click += (_, _) => OpenRemoveMenu();
        elements.Add(removeUser);

        TransparentButton next = new TransparentButton("Next", _settings.ButtonText, _settings.ButtonFontSize);
        Grid.SetRow(next, 10);
        Grid.SetColumn(next, 6);
        Grid.SetColumnSpan(next, 3);
        next.Click += (_, _) => NextSinger();
        elements.Add(next);
        _nextButton = next;

        //picture in the bottom-left corner (empty until one is chosen in Options)
        _logo = new Image()
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Grid.SetRow(_logo, 10);
        Grid.SetColumn(_logo, 0);
        Grid.SetColumnSpan(_logo, 3);
        elements.Add(_logo);

        TransparentButton prev = new TransparentButton("Previous", _settings.ButtonText, _settings.ButtonFontSize);
        Grid.SetRow(prev, 10);
        Grid.SetColumn(prev, 3);
        Grid.SetColumnSpan(prev, 3);
        prev.Click += (_, _) => PreviousSinger();
        elements.Add(prev);
        _prevButton = prev;

        TransparentButton options = new TransparentButton("Options", _settings.ButtonText, _settings.ButtonFontSize);
        Grid.SetRow(options, 0);
        Grid.SetColumn(options, 0);
        Grid.SetColumnSpan(options, 3);
        //drop-down list: Settings (colours, text sizes, Shuffle), Edit File (singer list in the text editor)
        //and Add/Change Image / Remove Image (picture in the bottom-left corner)
        MenuFlyoutItem settingsItem = new MenuFlyoutItem() { Text = "Settings" };
        settingsItem.Click += (_, _) => OpenOptionsMenu();
        MenuFlyoutItem editFileItem = new MenuFlyoutItem() { Text = "Edit File" };
        editFileItem.Click += (_, _) => OpenFile();
        MenuFlyoutItem imageItem = new MenuFlyoutItem() { Text = $"Add/Change Image (max {LogoWidth}×{LogoHeight} px)" };
        imageItem.Click += (_, _) => ChangeImage();
        MenuFlyoutItem removeImageItem = new MenuFlyoutItem() { Text = "Remove Image" };
        removeImageItem.Click += (_, _) => RemoveImage();
        MenuFlyout optionsList = new MenuFlyout()
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            Items = { settingsItem, editFileItem, imageItem, removeImageItem },
        };
        //the drop-down is drawn outside the scaled layout, so scale its text the same way the window is scaled
        optionsList.Opening += (_, _) =>
        {
            double scale = _window?.Content is FrameworkElement root && root.ActualHeight > 0 ? root.ActualHeight / DesignHeight : 1;
            settingsItem.FontSize = 22 * scale;
            editFileItem.FontSize = 22 * scale;
            imageItem.FontSize = 22 * scale;
            removeImageItem.FontSize = 22 * scale;
            removeImageItem.IsEnabled = File.Exists(LogoPath);     //greyed out when there's no picture
        };
        options.Flyout = optionsList;
        elements.Add(options);

        //scrollable pane with the singing order (rows 1-9, full width)
        _namesPanel = new StackPanel() { Spacing = 4, Padding = new Thickness(10) };
        Border namesPane = new Border()
        {
            Background = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            Child = new ScrollViewer() { Content = _namesPanel },
        };
        Grid.SetRow(namesPane, 1);
        Grid.SetRowSpan(namesPane, 9);
        Grid.SetColumn(namesPane, 0);
        Grid.SetColumnSpan(namesPane, 9);
        elements.Add(namesPane);

        //remember the buttons so their text colour and size can be changed from Options
        _buttons.AddRange(elements.OfType<TransparentButton>());

        AddAllElements(g, elements);
        elements.Clear();

        //fixed-size stage: the layout grid plus room for menus to open on top of it
        _stage = new Grid() { Width = DesignWidth, Height = DesignHeight };
        _stage.Children.Add(g);

        //background gradient fills the whole window; the stage scales inside it
        _gradientColor = new GradientStop { Color = _settings.Gradient, Offset = 1 };
        Grid root = new Grid()
        {
            Background = new LinearGradientBrush()
            {
                StartPoint = new Point(0.5, 0),
                EndPoint = new Point(0.5, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(100, 0, 0, 0), Offset = 0.25 },
                    _gradientColor,
                }
            },
            BackgroundSizing = BackgroundSizing.InnerBorderEdge,
        };
        root.Children.Add(new Viewbox() { Stretch = Stretch.Uniform, Child = _stage });

        return root;
    }

    private void AddAllElements(Grid g, List<UIElement> elements)
    {
        foreach (UIElement element in elements)
        {
            g.Children.Add(element);
        }
    }

    // ---------- names pane ----------

    /// <summary>Redraw the singing order, highlight whose turn it is and scroll to them.</summary>
    private void RefreshNames()
    {
        _namesPanel.Children.Clear();
        _currentRow = null;
        IReadOnlyList<string> order = _selector.Order;

        if (order.Count == 0)
        {
            _namesPanel.Children.Add(new TextBlock()
            {
                Text = "No singers yet. Click \"Add\" to start.",
                Foreground = new SolidColorBrush(_settings.NameText),
                FontSize = _settings.NameFontSize,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.7,
            });
            return;
        }

        for (int i = 0; i < order.Count; i++)
        {
            bool isCurrent = i == _selector.Index;
            bool isWaiting = _selector.IsWaiting(order[i]);

            TextBlock name = new TextBlock()
            {
                Text = $"{i + 1}.\t{order[i]}" + (isWaiting ? "   (next round)" : ""),
                Foreground = new SolidColorBrush(isWaiting ? _settings.NextRoundText : _settings.NameText),
                FontSize = _settings.NameFontSize,
                FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = isWaiting ? FontStyle.Italic : FontStyle.Normal,
            };

            Border row = new Border()
            {
                Child = name,
                Padding = new Thickness(12, 6, 12, 6),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(isCurrent ? _settings.Highlight : Colors.Transparent),
            };

            _namesPanel.Children.Add(row);
            if (isCurrent) _currentRow = row;
        }
    }

    /// <summary>Scroll the list so the highlighted row is on screen (only after Next / Previous).</summary>
    private void ScrollToCurrent()
    {
        if (_currentRow is not Border row) return;
        //the row was just created: it can only be scrolled to once it has been laid out
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            row.Loaded -= OnLoaded;
            row.StartBringIntoView();
        }
        row.Loaded += OnLoaded;
    }

    // ---------- pop-up menus ----------

    /// <summary>
    /// Show a menu on top of the main screen (inside the scaled stage, so it scales too).
    /// It spans the top row of buttons (left edge = Options button, right edge = Add button, top = their top)
    /// and is only as tall as its content: title at the top, content in the middle and the buttons side by side
    /// at the bottom. Once it reaches the window's height, the content (e.g. a long list of names) scrolls.
    /// Each button runs its action and then closes the menu.
    /// </summary>
    private void ShowMenu(string title, UIElement body, params (string label, Action action)[] actions)
    {
        //dark see-through layer that blocks clicks on the screen behind
        Grid overlay = new Grid() { Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)) };

        //rows: title, content (as tall as it needs, up to the space left), buttons
        Grid content = new Grid() { RowSpacing = 16 };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        content.Children.Add(new TextBlock()
        {
            Text = title,
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Colors.White),
        });

        Grid.SetRow((FrameworkElement)body, 1);
        content.Children.Add(body);

        //close the menu, then run what the chosen button does
        void Close(Action action)
        {
            _stage.Children.Remove(overlay);
            _menuOpen = false;
            _menuRows = null;
            action();
        }
        //for the presentation remote: hold down = first button (Add/Remove), hold up = last button (Cancel)
        _menuOpen = true;
        _menuConfirm = () => Close(actions[0].action);
        _menuCancel = () => Close(actions[^1].action);

        //buttons in one row, equal widths
        Grid buttonRow = new Grid() { ColumnSpacing = 8 };
        for (int i = 0; i < actions.Length; i++)
        {
            buttonRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            (string label, Action action) = actions[i];
            TransparentButton button = new TransparentButton(label, _settings.ButtonText, 18) { Height = 40 };
            button.Click += (_, _) => Close(action);
            Grid.SetColumn(button, i);
            buttonRow.Children.Add(button);
        }
        Grid.SetRow(buttonRow, 2);
        content.Children.Add(buttonRow);

        overlay.Children.Add(new Border()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,  //from the Options button's left edge to the Add button's right edge
            VerticalAlignment = VerticalAlignment.Top,          //grows downwards; can't be taller than the window
            Margin = new Thickness(LayoutPadding),              //same gap as the buttons (bottom gap keeps a full-height menu inside the window)
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(Colors.White),
            Background = new SolidColorBrush(Color.FromArgb(255, 30, 30, 30)),
            Child = content,
        });

        _stage.Children.Add(overlay);
    }

    /// <summary>
    /// Scrollable list of check boxes (with "Select all" on top).
    /// Returns the panel and a function that gives back the ticked names.
    /// </summary>
    private (UIElement body, Func<List<string>> getChecked) BuildCheckList(List<string> names, string emptyMessage)
    {
        if (names.Count == 0)
        {
            TextBlock empty = new TextBlock()
            {
                Text = emptyMessage,
                FontSize = 20,
                MaxWidth = 400,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Colors.White),
            };
            _menuRows = new List<(Border, CheckBox)>();
            return (empty, () => new List<string>());
        }

        StackPanel list = new StackPanel();
        List<CheckBox> boxes = new List<CheckBox>();

        CheckBox selectAll = new CheckBox() { Content = "Select all", FontSize = 20, FontWeight = FontWeights.Bold };
        selectAll.Click += (_, _) =>
        {
            foreach (CheckBox box in boxes)
            {
                box.IsChecked = selectAll.IsChecked;
            }
        };
        //each row sits in a Border, which is coloured when the presentation remote's cursor is on it
        _menuRows = new List<(Border, CheckBox)>();
        void AddRow(CheckBox box)
        {
            //the remote's Tab also reaches the window: only the coloured row is a cursor, no focus outline on a name
            box.IsTabStop = false;
            Border row = new Border() { Child = box, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 0, 6, 0) };
            _menuRows.Add((row, box));
            list.Children.Add(row);
        }
        AddRow(selectAll);

        foreach (string name in names)
        {
            CheckBox box = new CheckBox() { Content = name, FontSize = 20 };
            boxes.Add(box);
            AddRow(box);
        }
        _menuCursor = Math.Min(1, _menuRows.Count - 1);     //start on the first name
        _menuCursorShown = false;
        _menuMoves.Clear();

        ScrollViewer scroll = new ScrollViewer() { Content = list };
        return (scroll, () => boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Content).ToList());
    }

    /// <summary>
    /// Add: pick saved singers who aren't in the rotation yet (alphabetical).
    /// The first add of the night shuffles automatically. After that, new singers go in before the
    /// current singer; a Shuffle button is only there if it's turned on in Options.
    /// </summary>
    private void OpenAddMenu()
    {
        (UIElement body, Func<List<string>> getChecked) = BuildCheckList(
            _selector.Absent(),
            "Everyone in the file is already added. Use Options → Edit File to add new names.");

        if (_selector.Order.Count == 0)
        {
            ShowMenu("Add Singer", body,
                ("Add (auto shuffle)", () => { _selector.InsertSingers(getChecked()); RefreshNames(); }),
                ("Cancel", () => { }));
        }
        else if (_settings.ShowShuffle)
        {
            ShowMenu("Add Singer", body,
                ("Add", () => { _selector.InsertSingers(getChecked()); RefreshNames(); }),
                ("Shuffle", () => { _selector.InsertSingers(getChecked()); _selector.Shuffle(); RefreshNames(); }),
                ("Cancel", () => { }));
        }
        else
        {
            ShowMenu("Add Singer", body,
                ("Add", () => { _selector.InsertSingers(getChecked()); RefreshNames(); }),
                ("Cancel", () => { }));
        }
    }

    /// <summary>Remove: pick singers to take out of the rotation (alphabetical).</summary>
    private void OpenRemoveMenu()
    {
        (UIElement body, Func<List<string>> getChecked) = BuildCheckList(
            _selector.Present(),
            "Nobody has been added yet.");

        ShowMenu("Remove Singer", body,
            ("Remove", () => { _selector.RemoveSingers(getChecked()); RefreshNames(); }),
            ("Cancel", () => { }));
    }

    /// <summary>Options: R, G, B boxes (0-255) for each colour, + / - for the text sizes, Shuffle on/off.</summary>
    private void OpenOptionsMenu()
    {
        Grid form = new Grid() { RowSpacing = 10, ColumnSpacing = 6 };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int c = 0; c < 4; c++)
        {
            form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        //white text for labels in the form
        TextBlock Label(string text, int row, int column)
        {
            TextBlock label = new TextBlock()
            {
                Text = text,
                FontSize = 20,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Colors.White),
            };
            Grid.SetRow(label, row);
            Grid.SetColumn(label, column);
            form.Children.Add(label);
            return label;
        }

        int AddRow()
        {
            form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            return form.RowDefinitions.Count - 1;
        }

        //header row: R G B A (A = alpha: 0 invisible, 255 solid)
        int headerRow = AddRow();
        string[] headers = { "R", "G", "B", "A" };
        for (int c = 0; c < 4; c++)
        {
            Label(headers[c], headerRow, c + 1).HorizontalAlignment = HorizontalAlignment.Center;
        }

        //one row per colour (A box only if the alpha is editable); returns a function that reads the boxes back as a colour
        Func<Color> AddColorRow(string label, Color current, bool editAlpha = true)
        {
            int row = AddRow();
            Label(label, row, 0);

            byte[] values = { current.R, current.G, current.B, current.A };
            NumberBox[] boxes = new NumberBox[editAlpha ? 4 : 3];
            for (int c = 0; c < boxes.Length; c++)
            {
                boxes[c] = new NumberBox()
                {
                    Value = values[c],
                    Minimum = 0,
                    Maximum = 255,
                    FontSize = 18,
                    Padding = new Thickness(4, 5, 4, 6),     //slim padding so 4 boxes (R, G, B, A) fit 3-digit numbers
                    MinWidth = 0,
                    ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
                };
                Grid.SetRow(boxes[c], row);
                Grid.SetColumn(boxes[c], c + 1);
                form.Children.Add(boxes[c]);
            }

            //empty or invalid boxes count as 0; anything else is clamped to 0-255
            byte ReadBox(NumberBox box) => double.IsNaN(box.Value) ? (byte)0 : (byte)Math.Clamp(Math.Round(box.Value), 0, 255);
            return () => Color.FromArgb(editAlpha ? ReadBox(boxes[3]) : current.A, ReadBox(boxes[0]), ReadBox(boxes[1]), ReadBox(boxes[2]));
        }

        //one row per text size: [-] size [+], stopping at the limits; returns a function that reads the size
        Func<int> AddSizeRow(string label, int current, int min, int max)
        {
            int row = AddRow();
            Label(label, row, 0);

            int size = current;
            TransparentButton minus = new TransparentButton("−", _settings.ButtonText, 24) { Height = 40 };
            TransparentButton plus = new TransparentButton("+", _settings.ButtonText, 24) { Height = 40 };
            TextBlock value = Label("", row, 2);
            value.HorizontalAlignment = HorizontalAlignment.Center;

            void Show()
            {
                value.Text = size.ToString();
                minus.IsEnabled = size > min;
                plus.IsEnabled = size < max;
            }

            minus.Click += (_, _) => { size = Math.Max(min, size - AppSettings.FontSizeStep); Show(); };
            plus.Click += (_, _) => { size = Math.Min(max, size + AppSettings.FontSizeStep); Show(); };
            Show();

            Grid.SetRow(minus, row);
            Grid.SetColumn(minus, 1);
            Grid.SetRow(plus, row);
            Grid.SetColumn(plus, 3);
            form.Children.Add(minus);
            form.Children.Add(plus);

            return () => size;
        }

        Func<Color> buttonText = AddColorRow("Button text", _settings.ButtonText);
        Func<Color> gradient   = AddColorRow("Gradient", _settings.Gradient, editAlpha: false);
        Func<Color> highlight  = AddColorRow("Current singer", _settings.Highlight);
        Func<Color> nameText   = AddColorRow("This round text", _settings.NameText);
        Func<Color> nextRound  = AddColorRow("Next round text", _settings.NextRoundText);

        Func<int> buttonSize = AddSizeRow("Button text size", _settings.ButtonFontSize,
                                          AppSettings.MinButtonFontSize, AppSettings.MaxButtonFontSize);
        Func<int> nameSize   = AddSizeRow("Name text size", _settings.NameFontSize,
                                          AppSettings.MinNameFontSize, AppSettings.MaxNameFontSize);

        //Shuffle button in the Add menu: on/off
        int shuffleRow = AddRow();
        Label("Shuffle in Add menu", shuffleRow, 0);
        CheckBox showShuffle = new CheckBox() { IsChecked = _settings.ShowShuffle };
        Grid.SetRow(showShuffle, shuffleRow);
        Grid.SetColumn(showShuffle, 1);
        form.Children.Add(showShuffle);

        //the form keeps its natural height at the top of the menu
        form.VerticalAlignment = VerticalAlignment.Top;

        ShowMenu("Settings", form,
            ("Apply", () =>
            {
                _settings.ButtonText     = buttonText();
                _settings.Gradient       = gradient();
                _settings.Highlight      = highlight();
                _settings.NameText       = nameText();
                _settings.NextRoundText  = nextRound();
                _settings.ButtonFontSize = buttonSize();
                _settings.NameFontSize   = nameSize();
                _settings.ShowShuffle    = showShuffle.IsChecked == true;
                _settings.Save();
                ApplySettings();
            }),
            ("Cancel", () => { }));
    }

    /// <summary>Push the colours and text sizes from settings onto the screen.</summary>
    private void ApplySettings()
    {
        foreach (TransparentButton button in _buttons)
        {
            button.SetTextColor(_settings.ButtonText);
            button.FontSize = _settings.ButtonFontSize;
        }
        _gradientColor.Color = _settings.Gradient;
        RefreshNames();     //redraws names with the new text colour, size and highlight
    }

    // ---------- Add/Change Image ----------

    /// <summary>
    /// Let the user pick a .png or .jpg of at most LogoWidth × LogoHeight pixels with the system's file picker,
    /// then save it as logo.png next to settings.txt (always the same name, so a new pick replaces the old one).
    /// A smaller picture is centred on a transparent LogoWidth × LogoHeight canvas, so the gaps around it show through.
    /// </summary>
    private async void ChangeImage()
    {
        FileOpenPicker picker = new FileOpenPicker()
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            ViewMode = PickerViewMode.Thumbnail,
        };
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");

        StorageFile? file = await picker.PickSingleFileAsync();
        if (file == null) return;       //cancelled

        try
        {
            using SKBitmap? image = SKBitmap.Decode(file.Path);
            if (image == null)
            {
                ShowMessage("Add/Change Image", $"Couldn't read this picture:\n{file.Path}");
                return;
            }
            if (image.Width > LogoWidth || image.Height > LogoHeight)
            {
                ShowMessage("Add/Change Image",
                    $"The picture can be at most {LogoWidth} × {LogoHeight} pixels.\nThis one is {image.Width} × {image.Height}.");
                return;
            }

            //full-size transparent canvas with the picture in the middle
            using SKBitmap canvasImage = new SKBitmap(LogoWidth, LogoHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
            using (SKCanvas canvas = new SKCanvas(canvasImage))
            {
                canvas.Clear(SKColors.Transparent);
                using SKImage picture = SKImage.FromBitmap(image);
                canvas.DrawImage(picture, (LogoWidth - image.Width) / 2f, (LogoHeight - image.Height) / 2f, SKSamplingOptions.Default);   //drawn 1:1, not resized
            }

            //saved as PNG whatever the original format (PNG keeps the transparency), so the name never changes
            using SKData png = canvasImage.Encode(SKEncodedImageFormat.Png, 100);
            Directory.CreateDirectory(Path.GetDirectoryName(LogoPath)!);
            File.WriteAllBytes(LogoPath, png.ToArray());
            LoadLogo();
        }
        catch (Exception ex)
        {
            ShowMessage("Add/Change Image", $"Couldn't use this picture:\n{ex.Message}");
        }
    }

    /// <summary>Delete logo.png and clear the bottom-left corner.</summary>
    private void RemoveImage()
    {
        try
        {
            File.Delete(LogoPath);      //no error if it's already gone
        }
        catch (Exception ex)
        {
            ShowMessage("Remove Image", $"Couldn't remove the picture:\n{ex.Message}");
        }
        LoadLogo();
    }

    /// <summary>Show logo.png in the bottom-left corner, if there is one.</summary>
    private void LoadLogo()
    {
        if (!File.Exists(LogoPath))
        {
            _logo.Source = null;
            return;
        }

        //load from a copy in memory, so a replaced logo.png isn't shown from the old cached picture
        BitmapImage bitmap = new BitmapImage();
        bitmap.SetSource(new MemoryStream(File.ReadAllBytes(LogoPath)).AsRandomAccessStream());
        _logo.Source = bitmap;
    }

    /// <summary>A small menu with a message and an OK button.</summary>
    private void ShowMessage(string title, string text)
    {
        TextBlock message = new TextBlock()
        {
            Text = text,
            FontSize = 18,
            MaxWidth = 360,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Colors.White),
        };
        ShowMenu(title, message, ("OK", () => { }));
    }

    // ---------- Edit File ----------

    /// <summary>Open the singers file in the system's default text editor (one name per line).</summary>
    private void OpenFile()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_selector.FileName) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            TextBlock message = new TextBlock()
            {
                Text = $"Couldn't open the file:\n{_selector.FileName}\n\n{ex.Message}",
                FontSize = 18,
                MaxWidth = 500,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Colors.White),
            };
            ShowMenu("Edit File", message, ("OK", () => { }));
        }
    }

    // ---------- presentation remote ----------

    /// <summary>What a presentation remote button did. The remote itself turns a held button into a different key.</summary>
    private enum RemoteKey
    {
        Next,           //down button (Page Down)
        Previous,       //up button (Page Up)
        HoldNext,       //down button held (the remote sends "b")
        HoldPrevious,   //up button held (the remote toggles: Shift+F5 one time, Escape the next, like slideshow start/end)
        Select,         //Tab button
    }

    //Windows virtual-key codes and macOS key codes for Page Up / Page Down
    private const int WinPageUp = 0x21, WinPageDown = 0x22;
    private const long MacPageUp = 0x74, MacPageDown = 0x79;

    //the OS calls these back; keeping them in a field stops the garbage collector from freeing them
    private static readonly List<Delegate> _nativeCallbacks = new List<Delegate>();
    private DBus.DBusConnection? _shortcutsConnection;

    //the open menu (any menu), for the remote: hold down / hold up press its first / last button
    private bool _menuOpen;
    private Action? _menuConfirm;
    private Action? _menuCancel;
    //rows of the open Add/Remove check list (null if none is open) and where the remote's cursor is
    private List<(Border row, CheckBox box)>? _menuRows;
    private int _menuCursor;
    private bool _menuCursorShown;

    /// <summary>
    /// Listen to the presentation remote, whether or not KaraoQueue has focus:
    /// down = NextSinger, up = PreviousSinger, hold down = Add menu, hold up = Remove menu,
    /// and in those menus down/up move through the names, Tab ticks/unticks, hold down = Add/Remove, hold up = Cancel.
    /// Linux: reads the remote itself (needs the udev rule the .rpm/.deb install), so the real keyboard keeps all its keys;
    ///        without the rule it falls back to the desktop's global shortcuts (Page Down / Page Up only, GNOME asks once).
    /// Windows: keyboard hook takes Page Down / Page Up while another app is in front; Raw Input picks the hold and Tab keys
    ///          from the remote only, and its Page Down / Page Up while KaraoQueue is in front (the hook isn't called then).
    /// macOS: key tap takes Page Down / Page Up (Accessibility permission); the remote is read through IOKit (Input Monitoring).
    /// </summary>
    private void StartPresenterKeys()
    {
        //the listeners run on their own threads; the singer list may only be changed on the UI thread
        Action<RemoteKey> press = key => _window?.DispatcherQueue.TryEnqueue(() => HandleRemoteKey(key));

        try
        {
            if (OperatingSystem.IsWindows())
            {
                StartWindowsKeyHook(press);
            }
            else if (OperatingSystem.IsMacOS())
            {
                StartMacKeyTap(press);
                StartMacRemoteReader(press);
            }
            else if (OperatingSystem.IsLinux())
            {
                if (LinuxCanReadRemote())
                {
                    StartLinuxRemoteReader(press);
                }
                else
                {
                    _ = StartLinuxShortcutsAsync(press);
                    OfferRemotePermission(press);      //e.g. the AppImage, which can't install the udev rule itself
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Presenter keys unavailable: {ex}");
        }
    }

    /// <summary>Do what a remote button means right now (on the UI thread).</summary>
    private void HandleRemoteKey(RemoteKey key)
    {
        //Add/Remove check list open: move through it, tick, confirm or cancel
        if (_menuRows != null)
        {
            switch (key)
            {
                case RemoteKey.Next: MoveMenuCursor(1); break;
                case RemoteKey.Previous: MoveMenuCursor(-1); break;
                case RemoteKey.Select: ToggleMenuRow(); break;
                case RemoteKey.HoldNext: _menuConfirm?.Invoke(); break;
                case RemoteKey.HoldPrevious: _menuCancel?.Invoke(); break;
            }
            return;
        }

        switch (key)
        {
            case RemoteKey.Next:
                ShowPressed(_nextButton);
                NextSinger();
                break;
            case RemoteKey.Previous:
                ShowPressed(_prevButton);
                PreviousSinger();
                break;
            case RemoteKey.HoldNext:
                if (!_menuOpen) { OpenAddMenu(); ShowMenuCursor(); }
                break;
            case RemoteKey.HoldPrevious:
                if (!_menuOpen) { OpenRemoveMenu(); ShowMenuCursor(); }
                break;
        }
    }

    /// <summary>Colour the row the remote's cursor is on and scroll it into view.</summary>
    private void ShowMenuCursor()
    {
        if (_menuRows == null || _menuRows.Count == 0) return;
        _menuCursorShown = true;
        for (int i = 0; i < _menuRows.Count; i++)
        {
            _menuRows[i].row.Background = i == _menuCursor ? new SolidColorBrush(_settings.Highlight) : null;
        }
        _menuRows[_menuCursor].row.StartBringIntoView();
    }

    //The remote sends Tab about 0.6 s after it's pressed, but down/up straight away, so "Tab, then down" arrives as
    //"down, then Tab". A Tab that arrives less than this long after a cursor move was pressed before that move.
    //(Measured: Tab then down arrives 435-512 ms apart, down then Tab 702-708 ms apart.)
    private const long RemoteTabLateMs = 600;
    //cursor moves of the open check list: when each happened and the row the cursor was on before it
    private readonly List<(long time, int from)> _menuMoves = new List<(long, int)>();

    private void MoveMenuCursor(int step)
    {
        if (_menuRows == null || _menuRows.Count == 0) return;
        //the first press only shows where the cursor is (e.g. after the menu was opened with the mouse)
        if (_menuCursorShown)
        {
            int from = _menuCursor;
            _menuCursor = Math.Clamp(_menuCursor + step, 0, _menuRows.Count - 1);
            if (_menuCursor != from) _menuMoves.Add((Environment.TickCount64, from));
        }
        ShowMenuCursor();
    }

    /// <summary>
    /// Tick or untick the row the cursor was on when Tab was pressed ("Select all" ticks/unticks everyone, like
    /// clicking it). That's the row before any move that arrived less than RemoteTabLateMs before this Tab.
    /// </summary>
    private void ToggleMenuRow()
    {
        if (_menuRows == null || _menuRows.Count == 0) return;
        if (!_menuCursorShown) { ShowMenuCursor(); return; }

        long pressedAfter = Environment.TickCount64 - RemoteTabLateMs;
        int row = _menuCursor;
        (long time, int from) firstLate = _menuMoves.FirstOrDefault(m => m.time > pressedAfter);
        if (firstLate != default) row = firstLate.from;

        CheckBox box = _menuRows[row].box;
        box.IsChecked = box.IsChecked != true;
        if (row == 0)
        {
            foreach ((Border _, CheckBox other) in _menuRows.Skip(1)) other.IsChecked = box.IsChecked;
        }
    }

    private readonly Dictionary<Button, int> _pressCounts = new Dictionary<Button, int>();

    /// <summary>Show a button pressed for a moment, the same look as clicking it.</summary>
    private async void ShowPressed(Button button)
    {
        //count presses so a quick second press keeps it down instead of being released by the first one
        int press = _pressCounts.GetValueOrDefault(button) + 1;
        _pressCounts[button] = press;
        VisualStateManager.GoToState(button, "Pressed", false);
        await Task.Delay(220);
        if (_pressCounts[button] == press)
        {
            VisualStateManager.GoToState(button, button.IsPointerOver ? "PointerOver" : "Normal", false);
        }
    }

    // Windows: low-level keyboard hook -------------------------------------------------

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out WinMessage message, IntPtr window, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref WinMessage message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string? windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr rawInput, uint command, byte[]? data, ref uint size, uint headerSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, char[]? data, ref uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetProductString(IntPtr device, byte[] buffer, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinMessage
    {
        public IntPtr Window;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    //Windows: what the hook and Raw Input see, for finding remote problems (%AppData%\KaraoQueue\remote-log.txt)
    private static readonly string WindowsRemoteLog = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KaraoQueue", "remote-log.txt");

    private static void LogRemote(string text)
    {
        try
        {
            File.AppendAllText(WindowsRemoteLog, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    //when the hook last handled Page Down / Page Up, so Raw Input doesn't count the same press again
    private static long _hookHandledAt;

    private static void StartWindowsKeyHook(Action<RemoteKey> press)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(WindowsRemoteLog)!);
            File.WriteAllText(WindowsRemoteLog, "");
        }
        catch (Exception) { }
        Thread thread = new Thread(() =>
        {
            const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104, WM_INPUT = 0x00FF;
            LowLevelKeyboardProc callback = (nCode, wParam, lParam) =>
            {
                if (nCode >= 0)
                {
                    int key = Marshal.ReadInt32(lParam);    //first field of KBDLLHOOKSTRUCT = virtual-key code
                    if (key == WinPageDown || key == WinPageUp)
                    {
                        int message = (int)wParam;
                        bool down = message == WM_KEYDOWN || message == WM_SYSKEYDOWN;
                        LogRemote($"hook   key=0x{key:X2} {(down ? "down" : "up")} flags=0x{Marshal.ReadInt32(lParam, 8):X}");
                        if (down)
                        {
                            Interlocked.Exchange(ref _hookHandledAt, Environment.TickCount64);
                            press(key == WinPageDown ? RemoteKey.Next : RemoteKey.Previous);
                        }
                        return 1;      //swallow the key (down and up) so other apps don't get it
                    }
                }
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            };
            _nativeCallbacks.Add(callback);
            IntPtr hook = SetWindowsHookExW(WH_KEYBOARD_LL, callback, GetModuleHandleW(null), 0);
            LogRemote(hook == IntPtr.Zero ? $"keyboard hook FAILED, error {Marshal.GetLastWin32Error()}" : "keyboard hook installed");

            //Raw Input says which keyboard a key came from, so the remote's b / Escape / Tab can be told apart
            //from the real keyboard's. (They still reach the app in front too: Windows can't block keys per keyboard.)
            const uint RIDEV_INPUTSINK = 0x100;
            IntPtr sink = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            RawInputDevice keyboards = new RawInputDevice() { UsagePage = 1, Usage = 6, Flags = RIDEV_INPUTSINK, Target = sink };
            bool registered = RegisterRawInputDevices(new[] { keyboards }, 1, (uint)Marshal.SizeOf<RawInputDevice>());
            LogRemote(registered ? "raw input registered" : $"raw input FAILED, error {Marshal.GetLastWin32Error()}");

            Dictionary<IntPtr, bool> isRemote = new Dictionary<IntPtr, bool>();
            HashSet<ushort> held = new HashSet<ushort>();       //keys of the remote that are down (held keys repeat)

            //the hook and Raw Input are only called while this thread waits for messages
            while (GetMessageW(out WinMessage message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.Message == WM_INPUT)
                {
                    try { HandleWindowsRawKey(message.LParam, isRemote, held, press); }
                    catch (Exception ex) { LogRemote($"raw input error: {ex.Message}"); }
                }
                DispatchMessageW(ref message);
            }
        })
        { IsBackground = true, Name = "Presenter keys" };
        thread.Start();
    }

    private static void HandleWindowsRawKey(IntPtr rawInput, Dictionary<IntPtr, bool> isRemote, HashSet<ushort> held, Action<RemoteKey> press)
    {
        const uint RID_INPUT = 0x10000003;
        const ushort VK_TAB = 0x09, VK_ESCAPE = 0x1B, VK_B = 0x42, VK_F5 = 0x74;
        uint headerSize = (uint)(8 + 2 * IntPtr.Size);     //RAWINPUTHEADER: type, size, device handle, wParam

        uint size = 0;
        GetRawInputData(rawInput, RID_INPUT, null, ref size, headerSize);
        byte[] data = new byte[size];
        if (GetRawInputData(rawInput, RID_INPUT, data, ref size, headerSize) != size) return;
        if (BitConverter.ToUInt32(data, 0) != 1) return;     //1 = keyboard

        IntPtr device = IntPtr.Size == 8 ? (IntPtr)BitConverter.ToInt64(data, 8) : BitConverter.ToInt32(data, 8);
        ushort flags = BitConverter.ToUInt16(data, (int)headerSize + 2);
        ushort key = BitConverter.ToUInt16(data, (int)headerSize + 6);
        if (key != VK_B && key != VK_ESCAPE && key != VK_F5 && key != VK_TAB && key != WinPageDown && key != WinPageUp) return;

        if (!isRemote.TryGetValue(device, out bool remote))
        {
            remote = IsWindowsRemote(device);
            isRemote[device] = remote;
        }
        bool released = (flags & 1) != 0;
        LogRemote($"raw    key=0x{key:X2} {(released ? "up" : "down")} remote={remote} device=0x{device:X}");
        if (!remote) return;

        if (released) { held.Remove(key); return; }
        if (!held.Add(key)) return;      //still held from before: the key repeating

        switch (key)
        {
            case VK_B: press(RemoteKey.HoldNext); break;
            case VK_ESCAPE:
            case VK_F5: press(RemoteKey.HoldPrevious); break;      //Shift comes along with F5; it's ignored
            case VK_TAB: press(RemoteKey.Select); break;
            default:
                //Windows doesn't call the hook while KaraoQueue's own window is in front, and the window doesn't get the
                //keys either, so then this is what catches the remote's Page Down / Page Up.
                //While another app is in front the hook takes them (and keeps them from that app); don't count them twice.
                if (Environment.TickCount64 - Interlocked.Read(ref _hookHandledAt) > 300)
                {
                    press(key == WinPageDown ? RemoteKey.Next : RemoteKey.Previous);
                }
                break;
        }
    }

    /// <summary>True if the keyboard's product name contains "Present" (e.g. "Wireless Present Keyboard").</summary>
    private static bool IsWindowsRemote(IntPtr device)
    {
        const uint RIDI_DEVICENAME = 0x20000007;
        if (device == IntPtr.Zero) return false;
        uint length = 0;
        GetRawInputDeviceInfoW(device, RIDI_DEVICENAME, null, ref length);
        char[] name = new char[length];
        if (GetRawInputDeviceInfoW(device, RIDI_DEVICENAME, name, ref length) == uint.MaxValue) return false;

        IntPtr handle = CreateFileW(new string(name).TrimEnd('\0'), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1)) return false;
        try
        {
            byte[] product = new byte[256];
            return HidD_GetProductString(handle, product, (uint)product.Length)
                   && System.Text.Encoding.Unicode.GetString(product).TrimEnd('\0').Contains("present", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // macOS: Quartz event tap ----------------------------------------------------------

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    private delegate IntPtr EventTapCallback(IntPtr proxy, uint type, IntPtr keyEvent, IntPtr userInfo);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventTapCreate(uint tap, uint place, uint options, ulong eventsOfInterest, EventTapCallback callback, IntPtr userInfo);

    [DllImport(CoreGraphics)]
    private static extern long CGEventGetIntegerValueField(IntPtr keyEvent, uint field);

    [DllImport(CoreGraphics)]
    private static extern void CGEventTapEnable(IntPtr tap, bool enable);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFRunLoopGetCurrent();

    [DllImport(CoreFoundation)]
    private static extern void CFRunLoopAddSource(IntPtr runLoop, IntPtr source, IntPtr mode);

    [DllImport(CoreFoundation)]
    private static extern void CFRunLoopRun();

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, nint count, IntPtr keyCallBacks, IntPtr valueCallBacks);

    [DllImport(ApplicationServices)]
    private static extern bool AXIsProcessTrustedWithOptions(IntPtr options);

    private static void StartMacKeyTap(Action<RemoteKey> press)
    {
        Thread thread = new Thread(() =>
        {
            const uint SessionTap = 1, InsertAtHead = 0, CanChangeEvents = 0, KeycodeField = 9;
            const uint KeyDown = 10, KeyUp = 11, DisabledByTimeout = 0xFFFFFFFE, DisabledByUser = 0xFFFFFFFF;

            IntPtr tap = IntPtr.Zero;
            EventTapCallback callback = (proxy, type, keyEvent, userInfo) =>
            {
                if (type == DisabledByTimeout || type == DisabledByUser)
                {
                    CGEventTapEnable(tap, true);     //macOS switches a slow tap off; switch it back on
                    return keyEvent;
                }
                long key = CGEventGetIntegerValueField(keyEvent, KeycodeField);
                if (key == MacPageDown || key == MacPageUp)
                {
                    if (type == KeyDown) press(key == MacPageDown ? RemoteKey.Next : RemoteKey.Previous);
                    return IntPtr.Zero;     //swallow the key so other apps don't get it
                }
                return keyEvent;
            };
            _nativeCallbacks.Add(callback);

            //needs Accessibility permission: ask once, then keep trying until it's given
            AskMacAccessibility();
            ulong mask = (1UL << (int)KeyDown) | (1UL << (int)KeyUp);
            while ((tap = CGEventTapCreate(SessionTap, InsertAtHead, CanChangeEvents, mask, callback, IntPtr.Zero)) == IntPtr.Zero)
            {
                Thread.Sleep(2000);
            }

            IntPtr coreFoundation = NativeLibrary.Load(CoreFoundation);
            IntPtr commonModes = Marshal.ReadIntPtr(NativeLibrary.GetExport(coreFoundation, "kCFRunLoopCommonModes"));
            CFRunLoopAddSource(CFRunLoopGetCurrent(), CFMachPortCreateRunLoopSource(IntPtr.Zero, tap, 0), commonModes);
            CGEventTapEnable(tap, true);
            CFRunLoopRun();     //the tap is only called while this thread's run loop runs
        })
        { IsBackground = true, Name = "Presenter keys" };
        thread.Start();
    }

    /// <summary>Show macOS's "allow KaraoQueue to control this computer" prompt if permission isn't given yet.</summary>
    private static void AskMacAccessibility()
    {
        IntPtr appServices = NativeLibrary.Load(ApplicationServices);
        IntPtr coreFoundation = NativeLibrary.Load(CoreFoundation);
        IntPtr promptKey = Marshal.ReadIntPtr(NativeLibrary.GetExport(appServices, "kAXTrustedCheckOptionPrompt"));
        IntPtr yes = Marshal.ReadIntPtr(NativeLibrary.GetExport(coreFoundation, "kCFBooleanTrue"));
        IntPtr options = CFDictionaryCreate(IntPtr.Zero, new[] { promptKey }, new[] { yes }, 1,
            NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks"));
        AXIsProcessTrustedWithOptions(options);
    }


    // macOS: reading the remote through IOKit ------------------------------------------

    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";

    private delegate void HidDeviceCallback(IntPtr context, int result, IntPtr sender, IntPtr device);
    private delegate void HidValueCallback(IntPtr context, int result, IntPtr sender, IntPtr value);

    [DllImport(IOKit)] private static extern IntPtr IOHIDManagerCreate(IntPtr allocator, uint options);
    [DllImport(IOKit)] private static extern void IOHIDManagerSetDeviceMatching(IntPtr manager, IntPtr matching);
    [DllImport(IOKit)] private static extern void IOHIDManagerRegisterDeviceMatchingCallback(IntPtr manager, HidDeviceCallback callback, IntPtr context);
    [DllImport(IOKit)] private static extern void IOHIDManagerRegisterInputValueCallback(IntPtr manager, HidValueCallback callback, IntPtr context);
    [DllImport(IOKit)] private static extern void IOHIDManagerScheduleWithRunLoop(IntPtr manager, IntPtr runLoop, IntPtr mode);
    [DllImport(IOKit)] private static extern int IOHIDManagerOpen(IntPtr manager, uint options);
    [DllImport(IOKit)] private static extern IntPtr IOHIDDeviceGetProperty(IntPtr device, IntPtr key);
    [DllImport(IOKit)] private static extern IntPtr IOHIDValueGetElement(IntPtr value);
    [DllImport(IOKit)] private static extern nint IOHIDValueGetIntegerValue(IntPtr value);
    [DllImport(IOKit)] private static extern uint IOHIDElementGetUsagePage(IntPtr element);
    [DllImport(IOKit)] private static extern uint IOHIDElementGetUsage(IntPtr element);
    [DllImport(IOKit)] private static extern bool IOHIDRequestAccess(uint requestType);

    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);
    [DllImport(CoreFoundation)] private static extern bool CFStringGetCString(IntPtr text, byte[] buffer, nint size, uint encoding);
    [DllImport(CoreFoundation)] private static extern IntPtr CFNumberCreate(IntPtr allocator, nint type, ref int value);
    [DllImport(CoreFoundation)] private static extern bool CFNumberGetValue(IntPtr number, nint type, out int value);
    [DllImport(CoreFoundation)] private static extern nuint CFGetTypeID(IntPtr value);
    [DllImport(CoreFoundation)] private static extern nuint CFStringGetTypeID();
    [DllImport(CoreFoundation)] private static extern nuint CFNumberGetTypeID();

    private const uint Utf8 = 0x08000100;
    private const nint CFNumberInt32 = 3;

    private static IntPtr CFString(string text) => CFStringCreateWithCString(IntPtr.Zero, text, Utf8);

    /// <summary>A CFDictionary of string keys to whole numbers, e.g. a device matching rule.</summary>
    private static IntPtr CFNumberDictionary(params (string key, int value)[] entries)
    {
        IntPtr coreFoundation = NativeLibrary.Load(CoreFoundation);
        IntPtr[] keys = entries.Select(e => CFString(e.key)).ToArray();
        IntPtr[] values = entries.Select(e => { int v = e.value; return CFNumberCreate(IntPtr.Zero, CFNumberInt32, ref v); }).ToArray();
        return CFDictionaryCreate(IntPtr.Zero, keys, values, entries.Length,
            NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks"));
    }

    private static string MacDeviceString(IntPtr device, string key)
    {
        IntPtr value = IOHIDDeviceGetProperty(device, CFString(key));
        if (value == IntPtr.Zero || CFGetTypeID(value) != CFStringGetTypeID()) return "";
        byte[] buffer = new byte[512];
        return CFStringGetCString(value, buffer, buffer.Length, Utf8) ? System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0') : "";
    }

    private static int MacDeviceNumber(IntPtr device, string key)
    {
        IntPtr value = IOHIDDeviceGetProperty(device, CFString(key));
        if (value == IntPtr.Zero || CFGetTypeID(value) != CFNumberGetTypeID()) return 0;
        return CFNumberGetValue(value, CFNumberInt32, out int number) ? number : 0;
    }

    /// <summary>
    /// Watch for keyboards named "...Present..." and take ("seize") them, so their keys go only to KaraoQueue.
    /// If macOS doesn't allow taking it, it's still read (b / Escape / Tab then also reach the app in front).
    /// Needs Input Monitoring permission (macOS asks the first time).
    /// </summary>
    private static void StartMacRemoteReader(Action<RemoteKey> press)
    {
        Thread thread = new Thread(() =>
        {
            const uint SeizeDevice = 1, KeyboardPage = 7;
            const uint UsageB = 0x05, UsageEscape = 0x29, UsageTab = 0x2B, UsageF5 = 0x3E, UsagePageUp = 0x4B, UsagePageDown = 0x4E;
            IOHIDRequestAccess(1);     //1 = listen to input: shows the Input Monitoring prompt

            IntPtr coreFoundation = NativeLibrary.Load(CoreFoundation);
            IntPtr runLoop = CFRunLoopGetCurrent();
            IntPtr defaultMode = Marshal.ReadIntPtr(NativeLibrary.GetExport(coreFoundation, "kCFRunLoopDefaultMode"));
            HashSet<(int, int)> watching = new HashSet<(int, int)>();

            //finds every keyboard (now and plugged in later); remotes get a manager of their own that seizes them
            IntPtr finder = IOHIDManagerCreate(IntPtr.Zero, 0);
            IOHIDManagerSetDeviceMatching(finder, CFNumberDictionary(("DeviceUsagePage", 1), ("DeviceUsage", 6)));
            HidDeviceCallback found = (context, result, sender, device) =>
            {
                if (!MacDeviceString(device, "Product").Contains("present", StringComparison.OrdinalIgnoreCase)) return;
                int vendor = MacDeviceNumber(device, "VendorID"), product = MacDeviceNumber(device, "ProductID");
                if (!watching.Add((vendor, product))) return;

                IntPtr remote = IOHIDManagerCreate(IntPtr.Zero, 0);
                IOHIDManagerSetDeviceMatching(remote, CFNumberDictionary(("VendorID", vendor), ("ProductID", product),
                    ("DeviceUsagePage", 1), ("DeviceUsage", 6)));
                bool seized = true;
                HidValueCallback keyChanged = (ctx, res, snd, value) =>
                {
                    IntPtr element = IOHIDValueGetElement(value);
                    if (IOHIDElementGetUsagePage(element) != KeyboardPage || IOHIDValueGetIntegerValue(value) != 1) return;
                    switch (IOHIDElementGetUsage(element))
                    {
                        case UsageB: press(RemoteKey.HoldNext); break;
                        case UsageEscape:
                        case UsageF5: press(RemoteKey.HoldPrevious); break;
                        case UsageTab: press(RemoteKey.Select); break;
                        //not seized: the key tap already handles Page Down / Page Up
                        case UsagePageDown when seized: press(RemoteKey.Next); break;
                        case UsagePageUp when seized: press(RemoteKey.Previous); break;
                    }
                };
                _nativeCallbacks.Add(keyChanged);
                IOHIDManagerRegisterInputValueCallback(remote, keyChanged, IntPtr.Zero);
                IOHIDManagerScheduleWithRunLoop(remote, runLoop, defaultMode);
                if (IOHIDManagerOpen(remote, SeizeDevice) != 0)
                {
                    seized = false;
                    IOHIDManagerOpen(remote, 0);
                }
            };
            _nativeCallbacks.Add(found);
            IOHIDManagerRegisterDeviceMatchingCallback(finder, found, IntPtr.Zero);
            IOHIDManagerScheduleWithRunLoop(finder, runLoop, defaultMode);
            IOHIDManagerOpen(finder, 0);
            CFRunLoopRun();
        })
        { IsBackground = true, Name = "Presenter remote" };
        thread.Start();
    }

    // Linux: reading the remote itself (evdev) -----------------------------------------

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen(string path, int flags);

    [DllImport("libc", EntryPoint = "ioctl")]
    private static extern int LinuxIoctl(int fd, nuint request, nint argument);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint LinuxRead(int fd, byte[] buffer, nint count);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int LinuxClose(int fd);

    /// <summary>The remote's keyboard parts: /dev/input/eventN whose name contains "Present" and that has a Page Down key.</summary>
    private static IEnumerable<string> LinuxRemoteDevices()
    {
        const int KEY_PAGEDOWN = 109;
        foreach (string dir in Directory.GetDirectories("/sys/class/input", "event*"))
        {
            string name;
            string[] keyBits;
            try
            {
                name = File.ReadAllText(Path.Combine(dir, "device", "name"));
                keyBits = File.ReadAllText(Path.Combine(dir, "device", "capabilities", "key")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }
            catch (IOException) { continue; }
            if (!name.Contains("present", StringComparison.OrdinalIgnoreCase)) continue;

            //capabilities/key: 64-bit hex words, the last word holds keys 0-63
            int word = keyBits.Length - 1 - KEY_PAGEDOWN / 64;
            if (word < 0 || (Convert.ToUInt64(keyBits[word], 16) & (1UL << (KEY_PAGEDOWN % 64))) == 0) continue;
            yield return Path.Combine("/dev/input", Path.GetFileName(dir));
        }
    }

    /// <summary>
    /// True if the remote can be read directly: the udev rule (installed by the .rpm/.deb) is there,
    /// or a remote is plugged in and readable.
    /// </summary>
    private static bool LinuxCanReadRemote()
    {
        string[] rules = { "/usr/lib/udev/rules.d/70-karaoqueue-remote.rules", "/lib/udev/rules.d/70-karaoqueue-remote.rules", "/etc/udev/rules.d/70-karaoqueue-remote.rules" };
        if (rules.Any(File.Exists)) return true;
        try
        {
            return LinuxRemoteDevices().Any(device => { int fd = LinuxOpen(device, 0x80000); if (fd < 0) return false; LinuxClose(fd); return true; });
        }
        catch (Exception) { return false; }
    }

    //same as packaging/70-karaoqueue-remote.rules (installed by the .rpm/.deb)
    private const string RemoteUdevRule =
        "# KaraoQueue: lets the logged-in user read presentation remotes (keyboards named \"...Present...\") directly,\n" +
        "# so the remote's buttons control KaraoQueue without taking any keys from the real keyboard.\n" +
        "SUBSYSTEM==\"input\", KERNEL==\"event*\", ATTRS{name}==\"*[Pp]resent*\", TAG+=\"uaccess\"\n";

    /// <summary>
    /// Without the udev rule (AppImage, or run from the build folder): once a remote is plugged in, offer to install
    /// the rule with the system's password prompt (pkexec). Afterwards the remote is read directly, as with the .rpm/.deb.
    /// </summary>
    private void OfferRemotePermission(Action<RemoteKey> press)
    {
        if (!_settings.AskRemotePermission) return;

        DispatcherTimer check = new DispatcherTimer() { Interval = TimeSpan.FromSeconds(2) };
        check.Tick += (_, _) =>
        {
            if (_menuOpen) return;      //wait until no menu is open
            bool remoteFound;
            try { remoteFound = LinuxRemoteDevices().Any(); }
            catch (Exception) { remoteFound = false; }
            if (!remoteFound) return;
            check.Stop();

            TextBlock message = new TextBlock()
            {
                Text = "A presentation remote is plugged in.\n\n" +
                       "To use all its buttons (hold for Add/Remove, Tab to tick names) without taking keys from your keyboard, " +
                       "KaraoQueue needs permission to read it. This asks for your password once.\n\n" +
                       "Without it, only the remote's down/up buttons work.",
                FontSize = 18,
                MaxWidth = 500,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Colors.White),
            };
            ShowMenu("Presentation Remote", message,
                ("Allow", () => _ = InstallRemoteRuleAsync(press)),
                ("Don't ask again", () => { _settings.AskRemotePermission = false; _settings.Save(); }),
                ("Not now", () => { }));
        };
        check.Start();
    }

    /// <summary>Install the udev rule as root through pkexec, then start reading the remote.</summary>
    private async Task InstallRemoteRuleAsync(Action<RemoteKey> press)
    {
        string result;
        try
        {
            //the rule is passed as an argument ($1), so nothing in it is run as a command
            ProcessStartInfo start = new ProcessStartInfo("pkexec")
            {
                ArgumentList =
                {
                    "/bin/sh", "-c",
                    "printf '%s' \"$1\" > /etc/udev/rules.d/70-karaoqueue-remote.rules && " +
                    "udevadm control --reload-rules && udevadm trigger --subsystem-match=input --action=change",
                    "sh", RemoteUdevRule,
                },
            };
            using Process process = Process.Start(start)!;
            await process.WaitForExitAsync();
            if (process.ExitCode == 0)
            {
                StartLinuxRemoteReader(press);      //picks the remote up within a couple of seconds
                return;
            }
            result = process.ExitCode == 126 || process.ExitCode == 127
                ? "The password prompt was closed, so nothing was changed."
                : $"Installing the permission failed (code {process.ExitCode}).";
        }
        catch (Exception ex)
        {
            result = $"Couldn't ask for the password:\n{ex.Message}";
        }

        TextBlock message = new TextBlock()
        {
            Text = result + "\n\nIt will be offered again next time KaraoQueue starts.",
            FontSize = 18,
            MaxWidth = 500,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Colors.White),
        };
        ShowMenu("Presentation Remote", message, ("OK", () => { }));
    }

    /// <summary>
    /// Every 2 seconds look for remotes (plugged in now or later); each one found is "grabbed", so its keys go
    /// only to KaraoQueue, and read on a thread of its own. The real keyboard isn't touched.
    /// </summary>
    private static void StartLinuxRemoteReader(Action<RemoteKey> press)
    {
        HashSet<string> reading = new HashSet<string>();
        Thread finder = new Thread(() =>
        {
            const int O_RDONLY_CLOEXEC = 0x80000;
            const nuint EVIOCGRAB = 0x40044590;
            while (true)
            {
                try
                {
                    foreach (string device in LinuxRemoteDevices())
                    {
                        lock (reading) { if (reading.Contains(device)) continue; }
                        int fd = LinuxOpen(device, O_RDONLY_CLOEXEC);
                        if (fd < 0) continue;      //no permission (yet)
                        LinuxIoctl(fd, EVIOCGRAB, 1);
                        lock (reading) { reading.Add(device); }
                        new Thread(() => ReadLinuxRemote(fd, device, reading, press)) { IsBackground = true, Name = "Presenter remote" }.Start();
                    }
                }
                catch (Exception) { }
                Thread.Sleep(2000);
            }
        })
        { IsBackground = true, Name = "Presenter remote finder" };
        finder.Start();
    }

    private static void ReadLinuxRemote(int fd, string device, HashSet<string> reading, Action<RemoteKey> press)
    {
        const int EV_KEY = 1, KEY_ESC = 1, KEY_TAB = 15, KEY_B = 48, KEY_F5 = 63, KEY_PAGEUP = 104, KEY_PAGEDOWN = 109;
        byte[] inputEvent = new byte[24];      //struct input_event: time (16 bytes), type, code, value
        while (LinuxRead(fd, inputEvent, inputEvent.Length) == inputEvent.Length)
        {
            ushort type = BitConverter.ToUInt16(inputEvent, 16);
            ushort code = BitConverter.ToUInt16(inputEvent, 18);
            int value = BitConverter.ToInt32(inputEvent, 20);
            if (type != EV_KEY || value != 1) continue;      //only key presses (0 = release, 2 = held key repeating)
            switch (code)
            {
                case KEY_PAGEDOWN: press(RemoteKey.Next); break;
                case KEY_PAGEUP: press(RemoteKey.Previous); break;
                case KEY_B: press(RemoteKey.HoldNext); break;
                case KEY_ESC:
                case KEY_F5: press(RemoteKey.HoldPrevious); break;      //Shift comes along with F5; it's ignored
                case KEY_TAB: press(RemoteKey.Select); break;
            }
        }
        //unplugged: forget it, so it's picked up again when it comes back
        LinuxClose(fd);
        lock (reading) { reading.Remove(device); }
    }

    // Linux: desktop global shortcuts (xdg-desktop-portal), when the remote can't be read ---

    /// <summary>
    /// Write ~/.local/share/applications/karaoqueue.desktop (hidden from the app menu) so the desktop knows
    /// the app id "karaoqueue". Returns false if it couldn't be written.
    /// </summary>
    private static bool WriteDesktopFile()
    {
        try
        {
            string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            string file = Path.Combine(dataHome, "applications", "karaoqueue.desktop");
            string program = Environment.GetEnvironmentVariable("APPIMAGE") ?? Environment.ProcessPath!;   //the AppImage file itself, if run as one
            string icon = Path.Combine(AppContext.BaseDirectory, "icon.png");

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, string.Join("\n",
                "[Desktop Entry]",
                "Type=Application",
                "Name=KaraoQueue",
                "Comment=Shuffle and track the karaoke singer rotation",
                $"Exec=\"{program}\"",
                $"Icon={icon}",
                "Terminal=false",
                "NoDisplay=true",
                "StartupWMClass=KaraoQueue",
                ""));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    //writes a D-Bus call's arguments (by ref: MessageWriter is a struct, a copy would lose what's written)
    private delegate void WriteArgs(ref DBus.MessageWriter writer);

    private async Task StartLinuxShortcutsAsync(Action<RemoteKey> press)
    {
        const string Portal = "org.freedesktop.portal.Desktop";
        const string PortalPath = "/org/freedesktop/portal/desktop";
        const string Shortcuts = "org.freedesktop.portal.GlobalShortcuts";

        try
        {
            DBus.DBusConnection connection = new DBus.DBusConnection(DBus.DBusAddress.Session!);
            await connection.ConnectAsync();
            _shortcutsConnection = connection;
            string sender = connection.UniqueName!.TrimStart(':').Replace('.', '_');

            //send a method call to the portal
            async Task Call(string @interface, string member, string signature, WriteArgs writeArgs)
            {
                DBus.MessageBuffer message = BuildMessage();
                await connection.CallMethodAsync(message);

                DBus.MessageBuffer BuildMessage()
                {
                    DBus.MessageWriter writer = connection.GetMessageWriter();
                    writer.WriteMethodCallHeader(Portal, PortalPath, @interface, member, signature, DBus.MessageFlags.None);
                    writeArgs(ref writer);
                    return writer.CreateMessage();
                }
            }

            //the portal answers later with a Response signal on a "request" path named after our token
            async Task<Dictionary<string, DBus.VariantValue>> Request(string member, string signature, string token, WriteArgs writeArgs)
            {
                TaskCompletionSource<Dictionary<string, DBus.VariantValue>> answer = new TaskCompletionSource<Dictionary<string, DBus.VariantValue>>();
                using IDisposable watch = await connection.WatchSignalAsync(Portal, $"{PortalPath}/request/{sender}/{token}",
                    "org.freedesktop.portal.Request", "Response",
                    (message, _) =>
                    {
                        DBus.Reader reader = message.GetBodyReader();
                        uint code = reader.ReadUInt32();
                        return (code, results: reader.ReadDictionaryOfStringToVariantValue());
                    },
                    (ex, response) =>
                    {
                        if (ex != null) answer.TrySetException(ex);
                        else if (response.code != 0) answer.TrySetException(new Exception($"{member} was refused (code {response.code})"));
                        else answer.TrySetResult(response.results);
                    },
                    null, false, DBus.ObserverFlags.None);
                await Call(Shortcuts, member, signature, writeArgs);
                return await answer.Task;
            }

            //say which app this is. The desktop only accepts "karaoqueue" if karaoqueue.desktop is installed:
            //the .rpm/.deb install it; for the AppImage (or a dev build) write a hidden one and try again.
            //Older systems don't have Register at all, which is fine.
            async Task Register() => await Call("org.freedesktop.host.portal.Registry", "Register", "sa{sv}", (ref DBus.MessageWriter w) =>
            {
                w.WriteString("karaoqueue");
                w.WriteDictionary(new Dictionary<string, DBus.VariantValue>());
            });
            try
            {
                await Register();
            }
            catch (DBus.DBusErrorReplyException ex) when (ex.Message.Contains("App info not found") && WriteDesktopFile())
            {
                await Task.Delay(1000);     //give the desktop a moment to notice the new file
                try { await Register(); } catch (DBus.DBusErrorReplyException) { }
            }
            catch (DBus.DBusErrorReplyException) { }

            Dictionary<string, DBus.VariantValue> session = await Request("CreateSession", "a{sv}", "karaoqueue_session", (ref DBus.MessageWriter w) =>
                w.WriteDictionary(new Dictionary<string, DBus.VariantValue>
                {
                    ["handle_token"] = "karaoqueue_session",
                    ["session_handle_token"] = "karaoqueue",
                }));
            string sessionPath = session["session_handle"].GetString();

            //Page Down / Page Up pressed anywhere → Activated signal with the shortcut's id
            await connection.WatchSignalAsync(Portal, PortalPath, Shortcuts, "Activated",
                (message, _) =>
                {
                    DBus.Reader reader = message.GetBodyReader();
                    reader.ReadObjectPathAsString();
                    return reader.ReadString();
                },
                (ex, id) =>
                {
                    if (ex != null) return;
                    if (id == "next") press(RemoteKey.Next);
                    else if (id == "previous") press(RemoteKey.Previous);
                },
                null, false, DBus.ObserverFlags.None);

            //ask for the two shortcuts (GNOME shows an "allow" dialog the first time)
            await Request("BindShortcuts", "oa(sa{sv})sa{sv}", "karaoqueue_bind", (ref DBus.MessageWriter w) =>
            {
                w.WriteObjectPath(sessionPath);
                DBus.ArrayStart list = w.WriteArrayStart(DBus.DBusType.Struct);
                foreach ((string id, string description, string key) in new[]
                         {
                             ("next", "Next singer", "Page_Down"),
                             ("previous", "Previous singer", "Page_Up"),
                         })
                {
                    w.WriteStructureStart();
                    w.WriteString(id);
                    w.WriteDictionary(new Dictionary<string, DBus.VariantValue>
                    {
                        ["description"] = description,
                        ["preferred_trigger"] = key,
                    });
                }
                w.WriteArrayEnd(list);
                w.WriteString("");      //no parent window
                w.WriteDictionary(new Dictionary<string, DBus.VariantValue> { ["handle_token"] = "karaoqueue_bind" });
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Global shortcuts unavailable: {ex}");
        }
    }
}
