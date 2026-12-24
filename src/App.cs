using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("DeskSplit")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace DeskSplit
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            // A second launch just brings up the one already running.
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "DeskSplit.Show", out first))
            {
                if (!first) { show.Set(); return; }
                try { Desktops.Connect(); Desktops.List(); }
                catch (Exception e)
                {
                    MessageBox.Show("DeskSplit can't control virtual desktops on this version of Windows.\n\n" + e.Message,
                        "DeskSplit", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                var window = new MainWindow();
                app.MainWindow = window;
                ThreadPool.RegisterWaitForSingleObject(show,
                    delegate { window.Dispatcher.BeginInvoke(new Action(window.Open)); }, null, -1, false);
                window.Open();
                app.Run();
            }
        }
    }

    class MainWindow : Window
    {
        const string DragFormat = "DeskSplit.Window";
        const uint AltShift = 0x1 | 0x4 | 0x4000; // Alt + Shift, no auto-repeat
        const string DefaultHint = "Alt+Shift+1–9 sends the window you're using to that desktop.  Alt+Shift+D opens DeskSplit.";

        readonly StackPanel board;
        readonly TextBlock hint;
        readonly Button undoButton;
        readonly Popup layoutsPopup;
        readonly DispatcherTimer timer;
        readonly DispatcherTimer hintTimer;
        readonly IntPtr handle;
        readonly Dictionary<IntPtr, ImageSource> icons = new Dictionary<IntPtr, ImageSource>();
        readonly string idleHint = DefaultHint;

        Layout undo;
        string shown = "";
        bool busy, dragging;
        readonly bool dark;

        public MainWindow()
        {
            Title = "DeskSplit";
            Width = 1000; Height = 560; MinWidth = 560; MinHeight = 340;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            UseLayoutRounding = true;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 13;

            dark = (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) as int?) == 0;
            Resources = (ResourceDictionary)XamlReader.Parse(Style.Replace("{COLORS}", dark ? Dark : Light));
            SetResourceReference(BackgroundProperty, "Bg");
            SetResourceReference(ForegroundProperty, "Text");

            var top = new DockPanel { Margin = new Thickness(20, 16, 20, 14), LastChildFill = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(buttons, Dock.Right);
            Button layoutsButton = null;
            DateTime closedAt = DateTime.MinValue;
            layoutsButton = MakeButton("Layouts  ▾", "Plain", "Save this arrangement, or bring back a saved one", delegate
            {
                // The same click that closes the open list must not open it again.
                if ((DateTime.UtcNow - closedAt).TotalMilliseconds > 250) ShowLayouts();
            });
            AutomationProperties.SetName(layoutsButton, "Layouts");
            layoutsPopup = new Popup
            {
                PlacementTarget = layoutsButton, Placement = PlacementMode.Bottom, StaysOpen = false,
                AllowsTransparency = true, HorizontalOffset = 8, VerticalOffset = 6
            };
            layoutsPopup.Closed += delegate { closedAt = DateTime.UtcNow; };
            buttons.Children.Add(layoutsButton);
            buttons.Children.Add(layoutsPopup);
            undoButton = MakeButton("Undo", "Plain", "Put the windows back where they were", Undo);
            undoButton.IsEnabled = false;
            buttons.Children.Add(undoButton);
            buttons.Children.Add(MakeButton("Merge into one", "Plain", "Move every window to the first desktop and close the others", Merge));
            buttons.Children.Add(MakeButton("Split by app", "Primary", "Give each app its own desktop", Split));
            top.Children.Add(buttons);
            var lead = Text("Drag a window onto another desktop", 15, "Text");
            lead.FontWeight = FontWeights.SemiBold;
            top.Children.Add(lead);

            hint = Text(idleHint, 12, "Muted");
            hint.Margin = new Thickness(20, 10, 20, 14);

            board = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 0, 8, 0) };
            var scroll = new ScrollViewer
            {
                Content = board,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false
            };

            var root = new DockPanel();
            DockPanel.SetDock(top, Dock.Top);
            DockPanel.SetDock(hint, Dock.Bottom);
            root.Children.Add(top);
            root.Children.Add(hint);
            root.Children.Add(scroll);
            Content = root;

            handle = new WindowInteropHelper(this).EnsureHandle();
            Desktops.Self = handle;
            int on = dark ? 1 : 0;
            Native.DwmSetWindowAttribute(handle, 20, ref on, 4);
            HwndSource.FromHwnd(handle).AddHook(Hook);

            var taken = new List<string>();
            for (uint i = 1; i <= 9; i++)
                if (!Native.RegisterHotKey(handle, (int)i, AltShift, 0x30 + i)) taken.Add("Alt+Shift+" + i);
            if (!Native.RegisterHotKey(handle, 10, AltShift, 0x44)) taken.Add("Alt+Shift+D");
            if (taken.Count > 0)
                hint.Text = idleHint = "Another program already uses " + string.Join(", ", taken) + ", so those shortcuts won't work here.";

            var exeIcon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            Icon = Imaging.CreateBitmapSourceFromHIcon(exeIcon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            hintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            hintTimer.Tick += delegate { hintTimer.Stop(); hint.Text = idleHint; };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += delegate { Refresh(); };
            // Does no work while minimized; the shortcuts are event-driven and still work.
            StateChanged += delegate
            {
                timer.IsEnabled = WindowState != WindowState.Minimized;
                if (timer.IsEnabled) Refresh();
            };
            Loaded += delegate { timer.Start(); };
            // Clicking anywhere else finishes a rename.
            PreviewMouseDown += delegate
            {
                var box = Keyboard.FocusedElement as TextBox;
                if (box != null && !box.IsMouseOver) Keyboard.ClearFocus();
            };
        }

        public void Open()
        {
            Refresh();
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Native.SetForegroundWindow(handle);
        }

        IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == 0x0312) // WM_HOTKEY
            {
                handled = true;
                int id = (int)w;
                if (id == 10) Open(); else SendActiveWindow(id);
            }
            return IntPtr.Zero;
        }

        #region Actions

        // Runs a desktop action. If Explorer restarted, the old connection is dead: reconnect and retry once.
        void Do(Action action)
        {
            if (busy) return;
            busy = true;
            try
            {
                try { action(); }
                catch (Exception e)
                {
                    if (!(e is COMException || e is InvalidComObjectException || e is InvalidCastException)) throw;
                    Desktops.Connect();
                    action();
                }
            }
            catch (Exception e)
            {
                if (!(e is ExternalException || e is InvalidComObjectException || e is InvalidCastException || e is ArgumentException
                    || e is System.IO.IOException || e is UnauthorizedAccessException)) throw;
                Say("That didn't work: " + e.Message);
            }
            finally { busy = false; }
        }

        void Say(string message)
        {
            hint.Text = message;
            hintTimer.Stop();
            hintTimer.Start();
        }

        void Split()
        {
            Do(delegate
            {
                var before = Desktops.Snapshot();
                int failed = Desktops.SplitByApp();
                SetUndo(before);
                Say(failed == 0 ? "Each app is on its own desktop. Win+Ctrl+Left/Right switches between them."
                                : "Windows wouldn't let " + failed + " window(s) move; the rest are split.");
            });
            Refresh();
        }

        void Merge()
        {
            Do(delegate
            {
                var before = Desktops.Snapshot();
                Desktops.MergeAll();
                SetUndo(before);
                Say("Everything is on one desktop.");
            });
            Refresh();
        }

        void Undo()
        {
            Do(delegate
            {
                if (undo == null) return;
                Desktops.Restore(undo);
                SetUndo(null);
                Say("Windows are back where they were.");
            });
            Refresh();
        }

        void SetUndo(Layout layout)
        {
            undo = layout;
            undoButton.IsEnabled = layout != null;
        }

        // index == desktop count means "a new desktop".
        void MoveTo(IntPtr hwnd, int index)
        {
            Do(delegate
            {
                var before = Desktops.Snapshot();
                var desks = Desktops.List();
                if (index >= desks.Count)
                {
                    Desktops.Create();
                    desks = Desktops.List();
                    index = desks.Count - 1;
                }
                if (Desktops.Move(hwnd, desks[index])) SetUndo(before);
                else Say("Windows won't let that window change desktops.");
            });
            Refresh();
        }

        void SendActiveWindow(int number)
        {
            IntPtr hwnd = Native.GetAncestor(Native.GetForegroundWindow(), 3 /* root owner */);
            if (hwnd == IntPtr.Zero || hwnd == handle) return;
            MoveTo(hwnd, number - 1);
        }

        void GoTo(Win w)
        {
            Do(delegate
            {
                var desks = Desktops.List();
                if (w.Desk < desks.Count && !desks[w.Desk].Current) Desktops.Switch(desks[w.Desk]);
                if (Native.IsIconic(w.Hwnd)) Native.ShowWindow(w.Hwnd, 9);
                Native.SetForegroundWindow(w.Hwnd);
            });
            Refresh();
        }

        #endregion

        #region Saved layouts

        void ShowLayouts()
        {
            var list = new StackPanel { Width = 280 };
            var layouts = new List<SavedLayout>();
            Do(delegate { layouts = Layouts.Load(); });
            foreach (var l in layouts) list.Children.Add(LayoutRow(l));
            if (layouts.Count == 0)
            {
                var empty = Text("Put your windows where you want them, then save. One click brings that arrangement back.", 12, "Muted");
                empty.TextWrapping = TextWrapping.Wrap;
                empty.Margin = new Thickness(10, 8, 10, 10);
                list.Children.Add(empty);
            }
            var line = new Border { Height = 1, Margin = new Thickness(4, 4, 4, 4) };
            line.SetResourceReference(Border.BackgroundProperty, "Line");
            list.Children.Add(line);
            list.Children.Add(MakeButton("Save current layout…", "Row", "Remember which desktop each app is on now", delegate
            {
                layoutsPopup.IsOpen = false;
                AskAndSave();
            }));

            var frame = new Border
            {
                CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(6),
                Child = new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false }
            };
            frame.SetResourceReference(Border.BackgroundProperty, "Panel");
            frame.SetResourceReference(Border.BorderBrushProperty, "Line");
            layoutsPopup.Child = frame;
            layoutsPopup.IsOpen = true;
        }

        UIElement LayoutRow(SavedLayout layout)
        {
            Button remove = null;
            bool sure = false;
            remove = MakeButton("✕", "Small", "Delete this layout", delegate
            {
                if (!sure) { sure = true; remove.Content = "Delete?"; return; }
                Do(delegate { Layouts.Delete(layout.Name); });
                ShowLayouts();
            });
            AutomationProperties.SetName(remove, "Delete layout " + layout.Name);
            DockPanel.SetDock(remove, Dock.Right);

            var text = new StackPanel();
            text.Children.Add(Text(layout.Name, 13, "Text"));
            text.Children.Add(Text(Count(layout.Desks.Count, "desktop") + ", " + Count(layout.Apps.Count, "app"), 11.5, "Muted"));
            var apply = MakeButton(text, "Row", "Move your open apps to where they were in this layout", delegate
            {
                layoutsPopup.IsOpen = false;
                ApplyLayout(layout);
            });
            AutomationProperties.SetName(apply, "Apply layout " + layout.Name);

            var row = new DockPanel();
            row.Children.Add(remove);
            row.Children.Add(apply);
            return row;
        }

        static string Count(int n, string what) { return n + " " + what + (n == 1 ? "" : "s"); }

        void ApplyLayout(SavedLayout layout)
        {
            Do(delegate
            {
                var before = Desktops.Snapshot();
                SetUndo(before);
                var result = Layouts.Apply(layout);
                string message = "“" + layout.Name + "” is back.";
                if (result.Failed > 0) message += " Windows wouldn't let " + Count(result.Failed, "window") + " move.";
                if (result.NotOpen.Count > 0) message += " Not open right now: " + string.Join(", ", result.NotOpen) + ".";
                Say(message);
            });
            Refresh();
        }

        void AskAndSave()
        {
            var box = new TextBox { MaxLength = 40, Margin = new Thickness(0, 10, 0, 6) };
            box.SetResourceReference(StyleProperty, "Field");
            AutomationProperties.SetName(box, "Layout name");
            var note = Text("Remembers which desktop each open app is on.", 12, "Muted");

            var dialog = new Window
            {
                Title = "Save layout", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                FontFamily = FontFamily, FontSize = FontSize, UseLayoutRounding = true, Resources = Resources
            };
            dialog.SetResourceReference(BackgroundProperty, "Bg");
            dialog.SourceInitialized += delegate
            {
                int on = dark ? 1 : 0;
                Native.DwmSetWindowAttribute(new WindowInteropHelper(dialog).Handle, 20, ref on, 4);
            };

            var save = MakeButton("Save", "Primary", null, delegate { dialog.DialogResult = true; });
            save.IsDefault = true;
            save.IsEnabled = false;
            var cancel = MakeButton("Cancel", "Plain", null, delegate { });
            cancel.IsCancel = true;
            box.TextChanged += delegate
            {
                string name = box.Text.Trim();
                bool taken = name.Length > 0 && Layouts.Exists(name);
                save.IsEnabled = name.Length > 0;
                save.Content = taken ? "Replace" : "Save";
                note.Text = taken ? "You already have a layout with this name. Saving replaces it."
                                  : "Remembers which desktop each open app is on.";
            };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 18) };
            panel.Children.Add(Text("Name this layout", 15, "Text"));
            panel.Children.Add(box);
            panel.Children.Add(note);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            dialog.Loaded += delegate { box.Focus(); };

            if (dialog.ShowDialog() != true) return;
            string chosen = box.Text.Trim();
            Do(delegate
            {
                Layouts.Save(chosen);
                Say("Saved “" + chosen + "”. Bring it back any time from Layouts.");
            });
        }

        #endregion

        #region Board

        void Refresh()
        {
            if (busy || dragging || Keyboard.FocusedElement is TextBox) return;
            Do(delegate
            {
                if (IsVisible) Desktops.PinToAll(handle); // stay in view on every desktop
                var desks = Desktops.List();
                var windows = Desktops.Windows(desks);
                // Fixed order, so cards don't jump around as focus changes.
                windows = windows.OrderBy(w => w.AppName, StringComparer.CurrentCultureIgnoreCase).ThenBy(w => w.Hwnd.ToInt64()).ToList();

                string now = string.Join("\n", desks.Select(d => d.Id + d.Name + d.Current)) + "\n"
                           + string.Join("\n", windows.Select(w => w.Hwnd + "|" + w.Desk + "|" + w.Title));
                if (now == shown) return;
                shown = now;

                foreach (var gone in icons.Keys.Except(windows.Select(w => w.Hwnd)).ToList()) icons.Remove(gone);
                board.Children.Clear();
                foreach (var d in desks) board.Children.Add(Column(d, desks, windows.Where(w => w.Desk == d.Index).ToList()));
                board.Children.Add(NewColumn(desks.Count));
            });
        }

        UIElement Column(Desk desk, List<Desk> desks, List<Win> windows)
        {
            var name = new TextBox { Text = desk.Label, ToolTip = "Click to rename" };
            name.SetResourceReference(StyleProperty, "Name");
            AutomationProperties.SetName(name, "Name of desktop " + (desk.Index + 1));
            name.GotKeyboardFocus += delegate { name.SelectAll(); };
            name.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) name.Text = desk.Label;
                if (e.Key == Key.Enter || e.Key == Key.Escape) Keyboard.ClearFocus();
            };
            name.LostKeyboardFocus += delegate
            {
                string text = name.Text.Trim();
                if (text == desk.Label) return;
                Do(delegate { Desktops.Rename(desk, text); });
                shown = "";
                Dispatcher.BeginInvoke(new Action(Refresh));
            };

            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            if (desk.Current)
            {
                var here = Text("You're here", 11, "Accent");
                here.Margin = new Thickness(6, 0, 6, 0);
                actions.Children.Add(here);
            }
            else
            {
                var go = MakeButton("Go", "Small", "Switch to this desktop", delegate { Do(delegate { Desktops.Switch(desk); }); Refresh(); });
                AutomationProperties.SetName(go, "Go to " + desk.Label);
                actions.Children.Add(go);
            }
            if (desks.Count > 1)
            {
                var close = MakeButton("✕", "Small", "Close this desktop. Its windows move to the one next to it.", delegate
                {
                    Do(delegate
                    {
                        var before = Desktops.Snapshot();
                        Desktops.Remove(desk, desks[desk.Index == 0 ? 1 : desk.Index - 1]);
                        SetUndo(before);
                    });
                    Refresh();
                });
                AutomationProperties.SetName(close, "Close " + desk.Label);
                actions.Children.Add(close);
            }

            var header = new DockPanel { Margin = new Thickness(6, 4, 0, 8) };
            header.Children.Add(actions);
            header.Children.Add(name);

            var cards = new StackPanel();
            foreach (var w in windows) cards.Children.Add(Card(w, desks));
            if (windows.Count == 0)
            {
                var empty = Text("No windows", 12, "Muted");
                empty.Margin = new Thickness(8, 6, 8, 0);
                cards.Children.Add(empty);
            }
            var scroll = new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };

            var panel = new DockPanel();
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);
            panel.Children.Add(scroll);
            return DropZone(panel, desk.Index, desk.Current ? "Accent" : "Line");
        }

        UIElement NewColumn(int index)
        {
            var add = MakeButton("+  New desktop", "Ghost", "Click to add an empty desktop, or drop a window here",
                delegate { Do(Desktops.Create); Refresh(); });
            var zone = DropZone(add, index, "Line");
            zone.Width = 170;
            return zone;
        }

        Border DropZone(UIElement child, int index, string line)
        {
            var zone = new Border
            {
                Width = 262, Margin = new Thickness(0, 0, 12, 0), Padding = new Thickness(8),
                CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                Child = child, AllowDrop = true
            };
            zone.SetResourceReference(Border.BackgroundProperty, "Panel");
            zone.SetResourceReference(Border.BorderBrushProperty, line);
            zone.DragOver += delegate(object s, DragEventArgs e)
            {
                bool ours = e.Data.GetDataPresent(DragFormat);
                e.Effects = ours ? DragDropEffects.Move : DragDropEffects.None;
                if (ours) zone.SetResourceReference(Border.BackgroundProperty, "Drop");
                e.Handled = true;
            };
            zone.DragLeave += delegate { zone.SetResourceReference(Border.BackgroundProperty, "Panel"); };
            zone.Drop += delegate(object s, DragEventArgs e)
            {
                zone.SetResourceReference(Border.BackgroundProperty, "Panel");
                if (!e.Data.GetDataPresent(DragFormat)) return;
                var hwnd = new IntPtr((long)e.Data.GetData(DragFormat));
                // Move after the drag has finished, not from inside it.
                Dispatcher.BeginInvoke(new Action(delegate { MoveTo(hwnd, index); }));
            };
            return zone;
        }

        UIElement Card(Win w, List<Desk> desks)
        {
            var row = new DockPanel();
            var image = new Image { Source = IconOf(w), Width = 24, Height = 24, Margin = new Thickness(0, 0, 10, 0) };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            row.Children.Add(image);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Text(w.AppName, 13, "Text"));
            if (w.Title != w.AppName) text.Children.Add(Text(w.Title, 11.5, "Muted"));
            row.Children.Add(text);

            var card = MakeButton(row, "Card", w.Title + "\nClick to go to it, drag to move it", delegate { GoTo(w); });
            AutomationProperties.SetName(card, w.AppName + ": " + w.Title);

            var menu = new ContextMenu();
            foreach (var d in desks)
            {
                int index = d.Index;
                if (index == w.Desk) continue;
                var item = new MenuItem { Header = new TextBlock { Text = "Send to " + d.Label } };
                item.Click += delegate { MoveTo(w.Hwnd, index); };
                menu.Items.Add(item);
            }
            var fresh = new MenuItem { Header = "Send to a new desktop" };
            fresh.Click += delegate { MoveTo(w.Hwnd, desks.Count); };
            menu.Items.Add(fresh);
            // Rebuilding the board would close an open menu.
            menu.Opened += delegate { dragging = true; };
            menu.Closed += delegate { dragging = false; };
            card.ContextMenu = menu;

            Point start = new Point();
            card.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { start = e.GetPosition(this); };
            card.PreviewMouseMove += delegate(object s, MouseEventArgs e)
            {
                if (e.LeftButton != MouseButtonState.Pressed || dragging) return;
                var moved = e.GetPosition(this) - start;
                if (Math.Abs(moved.X) < 6 && Math.Abs(moved.Y) < 6) return;
                dragging = true;
                card.ReleaseMouseCapture();
                card.Opacity = 0.4;
                try { DragDrop.DoDragDrop(card, new DataObject(DragFormat, w.Hwnd.ToInt64()), DragDropEffects.Move); }
                finally { card.Opacity = 1; dragging = false; }
            };
            return card;
        }

        ImageSource IconOf(Win w)
        {
            ImageSource source;
            if (icons.TryGetValue(w.Hwnd, out source)) return source;
            try
            {
                bool storeApp = w.ExePath.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
                IntPtr icon = storeApp ? IntPtr.Zero : Native.WindowIcon(w.Hwnd);
                if (icon != IntPtr.Zero)
                {
                    source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                }
                else
                {
                    IntPtr bitmap = Native.AppBitmap(w.AppId, 48);
                    if (bitmap != IntPtr.Zero)
                    {
                        try { source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); }
                        finally { Native.DeleteObject(bitmap); }
                    }
                    else if (w.ExePath.Length > 0)
                    {
                        using (var i = System.Drawing.Icon.ExtractAssociatedIcon(w.ExePath))
                            source = Imaging.CreateBitmapSourceFromHIcon(i.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    }
                }
            }
            catch (Exception e)
            {
                // A missing icon is cosmetic; the card still shows the name.
                if (!(e is ExternalException || e is ArgumentException || e is System.IO.IOException)) throw;
            }
            return icons[w.Hwnd] = source;
        }

        static TextBlock Text(string text, double size, string color)
        {
            var t = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.ForegroundProperty, color);
            return t;
        }

        static Button MakeButton(object content, string style, string tip, Action click)
        {
            var b = new Button { Content = content, ToolTip = tip };
            b.SetResourceReference(StyleProperty, style);
            b.Click += delegate { click(); };
            return b;
        }

        #endregion

        #region Look

        const string Dark = @"
<SolidColorBrush x:Key='Bg' Color='#15171C'/><SolidColorBrush x:Key='Panel' Color='#1D2027'/>
<SolidColorBrush x:Key='CardBg' Color='#282C35'/><SolidColorBrush x:Key='Hover' Color='#343945'/>
<SolidColorBrush x:Key='Line' Color='#2E323C'/><SolidColorBrush x:Key='Text' Color='#ECEEF2'/>
<SolidColorBrush x:Key='Muted' Color='#9CA3B1'/><SolidColorBrush x:Key='Accent' Color='#5CC8A8'/>
<SolidColorBrush x:Key='AccentHover' Color='#78D8BC'/><SolidColorBrush x:Key='OnAccent' Color='#0C2A21'/>
<SolidColorBrush x:Key='Drop' Color='#1F3A34'/>";

        const string Light = @"
<SolidColorBrush x:Key='Bg' Color='#F4F5F7'/><SolidColorBrush x:Key='Panel' Color='#E9EBEF'/>
<SolidColorBrush x:Key='CardBg' Color='#FFFFFF'/><SolidColorBrush x:Key='Hover' Color='#DDE1E8'/>
<SolidColorBrush x:Key='Line' Color='#D5D9E0'/><SolidColorBrush x:Key='Text' Color='#1B1E25'/>
<SolidColorBrush x:Key='Muted' Color='#5C6472'/><SolidColorBrush x:Key='Accent' Color='#0F7A5C'/>
<SolidColorBrush x:Key='AccentHover' Color='#0B654C'/><SolidColorBrush x:Key='OnAccent' Color='#FFFFFF'/>
<SolidColorBrush x:Key='Drop' Color='#CFE9E0'/>";

        new const string Style = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
{COLORS}
<Style x:Key='Base' TargetType='Button'>
  <Setter Property='Foreground' Value='{DynamicResource Text}'/>
  <Setter Property='Background' Value='{DynamicResource CardBg}'/>
  <Setter Property='BorderBrush' Value='Transparent'/>
  <Setter Property='Padding' Value='14,7'/>
  <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
  <Setter Property='Template'><Setter.Value>
    <ControlTemplate TargetType='Button'>
      <Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='1' CornerRadius='6' Padding='{TemplateBinding Padding}'>
        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='{TemplateBinding VerticalContentAlignment}'/>
      </Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='{DynamicResource Accent}'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter TargetName='b' Property='Opacity' Value='0.4'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate>
  </Setter.Value></Setter>
  <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='{DynamicResource Hover}'/></Trigger></Style.Triggers>
</Style>
<Style x:Key='Plain' TargetType='Button' BasedOn='{StaticResource Base}'><Setter Property='Margin' Value='8,0,0,0'/></Style>
<Style x:Key='Primary' TargetType='Button' BasedOn='{StaticResource Plain}'>
  <Setter Property='Background' Value='{DynamicResource Accent}'/><Setter Property='Foreground' Value='{DynamicResource OnAccent}'/><Setter Property='FontWeight' Value='SemiBold'/>
  <Style.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter Property='Background' Value='{DynamicResource AccentHover}'/></Trigger></Style.Triggers>
</Style>
<Style x:Key='Small' TargetType='Button' BasedOn='{StaticResource Base}'>
  <Setter Property='Background' Value='Transparent'/><Setter Property='Foreground' Value='{DynamicResource Muted}'/><Setter Property='Padding' Value='8,3'/><Setter Property='FontSize' Value='12'/>
</Style>
<Style x:Key='Ghost' TargetType='Button' BasedOn='{StaticResource Base}'>
  <Setter Property='Background' Value='Transparent'/><Setter Property='Foreground' Value='{DynamicResource Muted}'/>
</Style>
<Style x:Key='Card' TargetType='Button' BasedOn='{StaticResource Base}'>
  <Setter Property='Padding' Value='10,8'/><Setter Property='Margin' Value='0,0,0,6'/><Setter Property='HorizontalContentAlignment' Value='Stretch'/>
</Style>
<Style x:Key='Row' TargetType='Button' BasedOn='{StaticResource Ghost}'>
  <Setter Property='Foreground' Value='{DynamicResource Text}'/><Setter Property='Padding' Value='10,7'/><Setter Property='HorizontalContentAlignment' Value='Left'/>
</Style>
<Style x:Key='Field' TargetType='TextBox'>
  <Setter Property='Foreground' Value='{DynamicResource Text}'/><Setter Property='CaretBrush' Value='{DynamicResource Text}'/><Setter Property='SelectionBrush' Value='{DynamicResource Accent}'/>
  <Setter Property='FontSize' Value='14'/>
  <Setter Property='Template'><Setter.Value>
    <ControlTemplate TargetType='TextBox'>
      <Border x:Name='b' Background='{DynamicResource CardBg}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='6' Padding='8,7'><ScrollViewer x:Name='PART_ContentHost' Focusable='False'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='{DynamicResource Accent}'/></Trigger></ControlTemplate.Triggers>
    </ControlTemplate>
  </Setter.Value></Setter>
</Style>
<Style TargetType='ToolTip'>
  <Setter Property='Foreground' Value='{DynamicResource Text}'/>
  <Setter Property='Template'><Setter.Value>
    <ControlTemplate TargetType='ToolTip'><Border Background='{DynamicResource CardBg}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='6' Padding='9,6'><ContentPresenter/></Border></ControlTemplate>
  </Setter.Value></Setter>
</Style>
<Style TargetType='ContextMenu'>
  <Setter Property='Foreground' Value='{DynamicResource Text}'/>
  <Setter Property='Template'><Setter.Value>
    <ControlTemplate TargetType='ContextMenu'><Border Background='{DynamicResource Panel}' BorderBrush='{DynamicResource Line}' BorderThickness='1' CornerRadius='8' Padding='5'><StackPanel IsItemsHost='True'/></Border></ControlTemplate>
  </Setter.Value></Setter>
</Style>
<Style TargetType='MenuItem'>
  <Setter Property='Foreground' Value='{DynamicResource Text}'/>
  <Setter Property='Template'><Setter.Value>
    <ControlTemplate TargetType='MenuItem'>
      <Border x:Name='b' Background='Transparent' CornerRadius='5' Padding='12,7'><ContentPresenter ContentSource='Header'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsHighlighted' Value='True'><Setter TargetName='b' Property='Background' Value='{DynamicResource Hover}'/></Trigger></ControlTemplate.Triggers>
    </ControlTemplate>
  </Setter.Value></Setter>
</Style>
<Style x:Key='Name' TargetType='TextBox'>
  <Setter Property='Background' Value='Transparent'/><Setter Property='Foreground' Value='{DynamicResource Text}'/><Setter Property='CaretBrush' Value='{DynamicResource Text}'/>
  <Setter Property='SelectionBrush' Value='{DynamicResource Accent}'/>
  <Setter Property='FontWeight' Value='SemiBold'/><Setter Property='FontSize' Value='13.5'/><Setter Property='MaxLength' Value='50'/>
  <Setter Property='Template'><Setter.Value>
    <ControlTemplate TargetType='TextBox'>
      <Border x:Name='b' Background='Transparent' BorderBrush='Transparent' BorderThickness='0,0,0,1' Padding='0,3'><ScrollViewer x:Name='PART_ContentHost' Focusable='False'/></Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='{DynamicResource Muted}'/></Trigger>
        <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='{DynamicResource Accent}'/></Trigger>
      </ControlTemplate.Triggers>
    </ControlTemplate>
  </Setter.Value></Setter>
</Style>
<Style x:Key='Thumb' TargetType='Thumb'><Setter Property='Template'><Setter.Value>
  <ControlTemplate TargetType='Thumb'><Border Background='{DynamicResource Muted}' Opacity='0.5' CornerRadius='3' Margin='2'/></ControlTemplate>
</Setter.Value></Setter></Style>
<Style TargetType='ScrollBar'>
  <Setter Property='Width' Value='10'/><Setter Property='MinWidth' Value='0'/>
  <Setter Property='Template'><Setter.Value>
    <ControlTemplate TargetType='ScrollBar'><Border Background='Transparent'><Track x:Name='PART_Track' IsDirectionReversed='True'><Track.Thumb><Thumb Style='{StaticResource Thumb}'/></Track.Thumb></Track></Border></ControlTemplate>
  </Setter.Value></Setter>
  <Style.Triggers><Trigger Property='Orientation' Value='Horizontal'>
    <Setter Property='Width' Value='Auto'/><Setter Property='Height' Value='10'/><Setter Property='MinHeight' Value='0'/>
    <Setter Property='Template'><Setter.Value>
      <ControlTemplate TargetType='ScrollBar'><Border Background='Transparent'><Track x:Name='PART_Track'><Track.Thumb><Thumb Style='{StaticResource Thumb}'/></Track.Thumb></Track></Border></ControlTemplate>
    </Setter.Value></Setter>
  </Trigger></Style.Triggers>
</Style>
</ResourceDictionary>";

        #endregion
    }
}
