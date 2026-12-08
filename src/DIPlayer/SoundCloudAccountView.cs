using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DIPlayer.Account;
using DIPlayer.Core;

namespace DIPlayer;

// Persistent SoundCloud sign-in: creates the account service and a compact account button in the SoundCloud rail.
public partial class MainWindow
{
    SoundCloudAccount? scAccountService;
    Button? scAccountButton;
    UI.Artwork? scAccountAvatar;
    TextBlock? scAccountGlyph, scAccountLabel;
    CancellationTokenSource? scAccountSignInCancel;

    partial void InitScAccount()
    {
        BuildScAccountButton();
        string[] args = Environment.GetCommandLineArgs();
        try { scAccountService = new SoundCloudAccount(ScAccountServer(args), DiagnosticLibraryDirectory()); }
        catch (Exception e) when (e is CatalogException or UriFormatException) { SyncScAccountButton(); return; }
        scAccount = scAccountService;
        scAccountService.Changed += () => Dispatcher.BeginInvoke(new Action(SyncScAccountButton));
        SyncScAccountButton();
        if (args.Contains("--selftest")) return; // never touch the network or a real session during self-tests
        var account = scAccountService;
        _ = Task.Run(async () =>
        {
            try { await account.Restore(CancellationToken.None); }
            catch (Exception) { } // offline or server unavailable: the cached identity stays, features retry on use
        });
    }

    /// <summary>InitScAccount runs before Loaded parses --server, so read it here as well.</summary>
    string ScAccountServer(string[] args)
    {
        if (serverOverride != null) return serverOverride;
        int si = Array.IndexOf(args, "--server");
        if (si >= 0 && si + 1 < args.Length) return args[si + 1];
        return string.IsNullOrWhiteSpace(settings.Server) ? DIPlayer.Storage.Settings.DefaultServer : settings.Server;
    }

    void BuildScAccountButton()
    {
        if (SoundCloudRail == null) return;
        scAccountGlyph = new TextBlock
        {
            Text = UI.Symbols.User, FontFamily = UI.Symbols.Font, FontSize = 17,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        scAccountAvatar = new UI.Artwork
        {
            Width = 26, Height = 26, DecodeWidth = 64, Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed, IsHitTestVisible = false
        };
        UI.RoundedClip.SetRadius(scAccountAvatar, 13);
        var face = new Grid { Width = 26, Height = 26, HorizontalAlignment = HorizontalAlignment.Center };
        face.Children.Add(scAccountGlyph);
        face.Children.Add(scAccountAvatar);
        scAccountLabel = new TextBlock
        {
            Text = "Sign in", FontFamily = FontFamily, FontWeight = FontWeights.Normal, FontSize = 9.5,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 44, Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false
        };
        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(face);
        content.Children.Add(scAccountLabel);
        scAccountButton = new Button { Style = (Style)FindResource("RailButton"), Height = 56, Margin = new Thickness(0, 10, 0, 3), Content = content, ToolTip = "Sign in to SoundCloud" };
        System.Windows.Automation.AutomationProperties.SetName(scAccountButton, "SoundCloud account");
        scAccountButton.Click += (_, _) => OpenScAccountMenu();
        scAccountButton.ContextMenuOpening += (_, e) => { e.Handled = true; OpenScAccountMenu(); };
        SoundCloudRail.Children.Add(scAccountButton);
    }

    void SyncScAccountButton()
    {
        if (scAccountButton == null || scAccountLabel == null || scAccountAvatar == null || scAccountGlyph == null) return;
        var account = scAccountService;
        bool signedIn = account is { SignedIn: true }, signingIn = account is { SigningIn: true };
        string? picture = signedIn ? account!.Avatar : null;
        scAccountAvatar.Url = string.IsNullOrWhiteSpace(picture) ? null : picture;
        scAccountAvatar.Visibility = scAccountAvatar.Url != null ? Visibility.Visible : Visibility.Collapsed;
        scAccountGlyph.Visibility = scAccountAvatar.Url != null ? Visibility.Collapsed : Visibility.Visible;
        string name = signedIn ? account!.UserName ?? "Account" : "";
        scAccountLabel.Text = account == null ? "Account" : signingIn && !signedIn ? "Waiting…" : signedIn ? name : "Sign in";
        scAccountLabel.Foreground = signedIn ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA));
        scAccountButton.ToolTip = account == null ? "SoundCloud account is unavailable"
            : signingIn ? "Finish signing in to SoundCloud in your browser"
            : signedIn ? "SoundCloud · " + name : "Sign in to SoundCloud";
    }

    void OpenScAccountMenu()
    {
        if (scAccountButton == null) return;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("TrackContextMenu"), FontFamily = FontFamily, FontWeight = FontWeight,
            PlacementTarget = scAccountButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Right
        };
        void Add(string header, Action? action)
        {
            var item = new MenuItem { Header = header, Style = (Style)FindResource("TrackContextMenuItem") };
            if (action == null) { item.IsEnabled = false; item.Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)); }
            else { Action run = action; item.Click += (_, _) => run(); }
            menu.Items.Add(item);
        }
        var account = scAccountService;
        if (account == null) Add("SoundCloud account is unavailable", null);
        else if (account.SigningIn)
        {
            Add("Waiting for sign-in in your browser…", null);
            if (scAccountSignInCancel != null) Add("Cancel sign-in", () => scAccountSignInCancel?.Cancel());
        }
        else if (account.SignedIn)
        {
            Add("Signed in as " + (account.UserName ?? "SoundCloud user"), null);
            Add("Sign in with another account", () => _ = ScAccountSignIn());
            Add("Sign out", () => _ = ScAccountSignOut());
        }
        else Add("Sign in with SoundCloud", () => _ = ScAccountSignIn());
        menu.IsOpen = true;
    }

    async Task ScAccountSignIn()
    {
        if (scAccountService is not { } account || scAccountSignInCancel != null) return;
        var cancel = new CancellationTokenSource();
        scAccountSignInCancel = cancel;
        try
        {
            await Guard(() => account.SignIn(new InlineProgress(message => Dispatcher.BeginInvoke(new Action(() => SetStatus(message)))), cancel.Token));
            if (cancel.IsCancellationRequested) SetStatus("SoundCloud sign-in canceled.");
        }
        finally
        {
            scAccountSignInCancel = null;
            cancel.Dispose();
            SyncScAccountButton();
        }
    }

    async Task ScAccountSignOut()
    {
        if (scAccountService is not { } account) return;
        await Guard(async () =>
        {
            await account.SignOut(CancellationToken.None);
            SetStatus("Signed out of SoundCloud.");
        });
    }
}
