using AMPIPTV.Services;
using LibVLCSharp.Shared;
using Microsoft.Maui.Storage;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
#if WINDOWS
using Microsoft.UI.Windowing;
using WinRT.Interop;
#endif

namespace AMPIPTV;

public partial class MainPage : ContentPage
{
    private const string FavoritesPreferenceKey = "AMPIPTV_FAVORITE_CHANNEL_KEYS";
    private const string AllCategoriesLabel = "Toate canalele";
    private const string MoviesFolderTokenKey = "AMPIPTV_MOVIES_FOLDER_TOKEN";
    private const string CartoonsFolderTokenKey = "AMPIPTV_CARTOONS_FOLDER_TOKEN";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".m4v", ".wmv", ".ts", ".m2ts",
        ".webm", ".mpg", ".mpeg", ".3gp", ".vob", ".mts"
    };

    private readonly List<TvChannel> allChannels = new();
    private readonly ObservableCollection<TvChannel> visibleChannels = new();
    private readonly ObservableCollection<CategoryItem> visibleCategories = new();
    private readonly HashSet<string> favoriteKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MediaItem> allMovieItems = new();
    private readonly List<MediaItem> allCartoonItems = new();
    private readonly ObservableCollection<MediaItem> visibleMovieItems = new();
    private readonly ObservableCollection<MediaItem> visibleCartoonItems = new();

    private bool deviceInitialized;
    private bool startupSplashPlayed;
    private bool deviceSyncInProgress;
    private bool updatingCategories;
    private string lastDeviceStatus = "unknown";
    private string currentSection = "TV";
    private string selectedCategory = AllCategoriesLabel;
    private CancellationTokenSource? approvalPollingCts;
    private CancellationTokenSource? pairingCts;
    private TvChannel? selectedChannel;
    private MediaItem? selectedMedia;
    private LibVLC? _libVLC;
    private LibVLCSharp.Shared.MediaPlayer? _vlcPlayer;
    private Media? _currentMedia;
    private bool _vlcInitialized;
    private bool _windowsVideoViewInitializationSubscribed;
    private bool _videoFullscreen;
    private GridLength _headerHeightBeforeVideoFullscreen = new GridLength(70);
    private bool _windowWasMaximizedBeforeVideoFullscreen;
    private readonly List<TvChannel> _channelOverlayChannels = new();
    private int _channelOverlayIndex = -1;

    public static MainPage? ActiveInstance { get; private set; }

    public MainPage()
    {
        InitializeComponent();
        ActiveInstance = this;

        ChannelsCollectionView.ItemsSource = visibleChannels;
        CategoriesCollectionView.ItemsSource = visibleCategories;
        MoviesCollectionView.ItemsSource = visibleMovieItems;
        CartoonsCollectionView.ItemsSource = visibleCartoonItems;
        LoadFavoriteKeys();
        MainApplicationLayout.SizeChanged += MainApplicationLayout_SizeChanged;

#if !WINDOWS
        // Pe Android/iOS nu este necesar un swap chain Windows.
        InitializeVlc();
#endif
    }


    // Pe Windows, LibVLC trebuie initializat abia dupa ce VideoView-ul WinUI
    // furnizeaza optiunile swap-chain. Altfel VLC poate deschide o fereastra
    // Direct3D11 separata in loc sa redea in suprafata AMPIPTV.
    private void Player_HandlerChanged(object? sender, EventArgs e)
    {
#if WINDOWS
        if (Player.Handler?.PlatformView is LibVLCSharp.Platforms.Windows.VideoView windowsView &&
            !_windowsVideoViewInitializationSubscribed)
        {
            _windowsVideoViewInitializationSubscribed = true;
            windowsView.Initialized += (_, args) =>
            {
                MainThread.BeginInvokeOnMainThread(() => InitializeVlc(args.SwapChainOptions));
            };
        }
#endif
    }

    private void InitializeVlc(string[]? swapChainOptions = null)
    {
        if (_vlcInitialized)
            return;

        try
        {
            // Aceasta este secventa folosita de exemplul oficial MAUI LibVLCSharp.
            _libVLC = new LibVLC(enableDebugLogs: true, swapChainOptions);
            _vlcPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVLC);
            _vlcPlayer.EncounteredError += (_, _) =>
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    PlayerStatusLabel.Text = "Eroare la redarea transmisiei VLC.";
                    PlayerHintLabel.IsVisible = true;
                });
            };

            Player.MediaPlayer = _vlcPlayer;
            _vlcInitialized = true;

            // Daca utilizatorul a selectat deja un canal in timp ce VideoView se initializa,
            // pornim canalul dupa ce suprafata video este gata.
            if (selectedChannel != null && PlayerPanel.IsVisible)
                StartSelectedChannel();
        }
        catch (Exception ex)
        {
            PlayerStatusLabel.Text = "Nu am putut iniÈ›ializa playerul VLC: " + ex.Message;
            PlayerHintLabel.IsVisible = true;
        }
    }
    private async Task PlayStartupSplashAsync()
    {
        SplashPanel.IsVisible = true;
        SplashPanel.Opacity = 1;

        ActivationPanel.IsVisible = false;
        MainApplicationLayout.IsVisible = false;

        SplashLogoImage.Opacity = 0;
        SplashLogoImage.Scale = 0.82;

        SplashBrandLabel.Opacity = 0;
        SplashTaglineLabel.Opacity = 0;

        // Aparitia siglei cu efect de lumina si marire.
        await Task.WhenAll(
            SplashLogoImage.FadeToAsync(1, 950, Easing.CubicOut),
            SplashLogoImage.ScaleToAsync(1, 950, Easing.CubicOut)
        );

        // Aparitia textului.
        await Task.WhenAll(
            SplashBrandLabel.FadeToAsync(1, 500, Easing.CubicOut),
            SplashTaglineLabel.FadeToAsync(1, 600, Easing.CubicOut)
        );

        // Pastram imaginea pe ecran.
        await Task.Delay(850);

        // Tranzitie eleganta.
        await SplashPanel.FadeToAsync(0, 450, Easing.CubicIn);

        SplashPanel.IsVisible = false;
        SplashPanel.Opacity = 1;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (!startupSplashPlayed)
        {
            startupSplashPlayed = true;
            await PlayStartupSplashAsync();
        }

        if (!deviceInitialized)
        {
            deviceInitialized = true;
            await InitializeDeviceConnectionAsync();
        }
        else if (lastDeviceStatus is "pending" or "waiting_playlist")
        {
            StartApprovalPolling();
        }
    }

    protected override void OnDisappearing()
    {
        StopApprovalPolling();
        pairingCts?.Cancel();
        base.OnDisappearing();
    }

    private async Task InitializeDeviceConnectionAsync()
    {
        try
        {
            await UpdateActivationIdentityAsync();

            OwnerEmailEntry.Text = AmpDeviceService.GetOwnerEmail();

            ActivationDeviceStatusLabel.Text = "NOT ACTIVATED";

            string savedEmail = AmpDeviceService.GetOwnerEmail();

            if (!string.IsNullOrWhiteSpace(savedEmail))
            {
                ActivationIdentityDetails.IsVisible = true;
                ShowActivation("Verificăm cererea de activare...");
                await SyncDeviceAsync();
            }
            else
            {
                ActivationIdentityDetails.IsVisible = false;
                ShowActivation("Introdu adresa de e-mail și trimite cererea de activare.");
            }
        }
        catch (Exception ex)
        {
            ActivationDeviceStatusLabel.Text = "CONNECTION ERROR";
            ShowActivation("Nu am putut identifica dispozitivul: " + ex.Message);
        }
    }

    private async void SendRequest_Clicked(object? sender, EventArgs e)
    {
        string email = (OwnerEmailEntry.Text ?? "").Trim().ToLowerInvariant();

        if (!System.Text.RegularExpressions.Regex.IsMatch(
            email,
            @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
        {
            ActivationStatusLabel.Text = "Introdu o adresă de e-mail validă.";
            OwnerEmailEntry.Focus();
            return;
        }

        try
        {
            AmpDeviceService.SaveOwnerEmail(email);
            ActivationIdentityDetails.IsVisible = true;

            await UpdateActivationIdentityAsync();

            ActivationStatusLabel.Text = "Trimitem cererea către administrator...";
            await SyncDeviceAsync();
        }
        catch (Exception ex)
        {
            ActivationDeviceStatusLabel.Text = "CONNECTION ERROR";
            ShowActivation("Nu am putut trimite cererea: " + ex.Message);
        }
    }

    private async Task UpdateActivationIdentityAsync()
    {
        AmpDeviceIdentity identity = await AmpDeviceService.GetIdentityAsync();

        ActivationDeviceIdLabel.Text = identity.DeviceId;

        ActivationMacLabel.Text =
            string.IsNullOrWhiteSpace(identity.MacAddress)
                ? "Indisponibil pe Android"
                : identity.MacAddress;
    }

    private async void CopyDeviceId_Clicked(object? sender, EventArgs e)
    {
        try
        {
            string deviceId = ActivationDeviceIdLabel.Text?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(deviceId) ||
                deviceId == "Se identifică dispozitivul...")
            {
                AmpDeviceIdentity identity = await AmpDeviceService.GetIdentityAsync();
                deviceId = identity.DeviceId;
                ActivationDeviceIdLabel.Text = deviceId;
            }

            await Clipboard.Default.SetTextAsync(deviceId);

            ActivationStatusLabel.Text =
                "Device ID copiat. Comunică acest identificator administratorului AMPIPTV.";
        }
        catch (Exception ex)
        {
            ActivationStatusLabel.Text = "Nu am putut copia Device ID: " + ex.Message;
        }
    }


    // --- Asociere TV prin cod: playlist adaugat de pe telefon ---
    // Flux suplimentar, disponibil doar dupa activare (Setari). Nu ocoleste
    // aprobarea administratorului si nu schimba sincronizarea existenta:
    // playlistul primit se salveaza prin acelasi mecanism (AMP-TV.m3u) si se
    // reincarca prin LoadPlaylistAsync. O sincronizare ulterioara cu serverul
    // poate suprascrie playlistul cu cel din portalul administratorului.

    private async void PairWithPhone_Clicked(object? sender, EventArgs e)
    {
        if (pairingCts != null)
            return;

        pairingCts = new CancellationTokenSource();
        CancellationToken token = pairingCts.Token;

        PairWithPhoneButton.IsEnabled = false;
        CancelPairingButton.IsVisible = true;
        PairingActivity.IsVisible = true;
        PairingActivity.IsRunning = true;
        PairingCodeLabel.Text = "";
        PairingQrBorder.IsVisible = false;
        PairingStatusLabel.Text = "Generez codul TV...";

        try
        {
            var client = new TvPairingClient();
            var (session, error) = await client.CreatePairingAsync(token);

            if (session == null)
            {
                PairingStatusLabel.Text =
                    error?.Message ?? "Nu am putut genera codul TV.";
                return;
            }

            PairingCodeLabel.Text = session.Code;
            PairingQrView.Value = TvPairingOptions.MobilePageUrl(session.Code);
            PairingQrBorder.IsVisible = true;
            PairingStatusLabel.Text =
                "Scanează codul QR cu telefonul sau deschide pagina AMPIPTV, " +
                "introdu codul și lipește linkul playlistului. Codul expiră în 10 minute.";

            var progress = new Progress<string>(
                message => PairingStatusLabel.Text = message);

            TvPairingResult result =
                await client.WaitForPlaylistAsync(session, progress, token);

            if (result.Status != TvPairingStatus.Ready ||
                string.IsNullOrWhiteSpace(result.PlaylistUrl))
            {
                PairingStatusLabel.Text = result.Message;
                return;
            }

            PairingStatusLabel.Text = "Am primit playlistul. Îl descarc și îl încarc...";

            string? playlistPath =
                await DownloadAndSavePairedPlaylistAsync(result.PlaylistUrl, token);

            if (playlistPath == null)
            {
                PairingStatusLabel.Text =
                    "Playlistul primit nu este un M3U valid. Verifică linkul și încearcă din nou.";
                return;
            }

            PairingStatusLabel.Text = "Playlistul de pe telefon a fost încărcat.";
            PlaylistStatusLabel.Text = "Playlist adăugat de pe telefon";
            SettingsPlaylistLabel.Text = "Playlist adăugat de pe telefon, prin cod TV.";

            ShowSection("TV");
            await LoadPlaylistAsync(playlistPath);
        }
        catch (OperationCanceledException)
        {
            PairingStatusLabel.Text = "Asocierea a fost anulată.";
        }
        catch (Exception)
        {
            // Fara detalii in mesaj: URL-ul playlistului poate contine
            // credidentialele furnizorului si nu trebuie afisat/logat.
            PairingStatusLabel.Text =
                "Nu am putut finaliza asocierea. Verifică internetul și încearcă din nou.";
        }
        finally
        {
            pairingCts?.Dispose();
            pairingCts = null;
            PairWithPhoneButton.IsEnabled = true;
            CancelPairingButton.IsVisible = false;
            PairingActivity.IsRunning = false;
            PairingActivity.IsVisible = false;
            if (SettingsPanel.IsVisible)
                PairWithPhoneButton.Focus();
        }
    }

    private void CancelPairing_Clicked(object? sender, EventArgs e)
    {
        try { pairingCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static async Task<string?> DownloadAndSavePairedPlaylistAsync(
        string playlistUrl,
        CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        string content = await http.GetStringAsync(playlistUrl, cancellationToken);
        return await AmpDeviceService.SavePlaylistContentAsync(content);
    }

    private async void RefreshPlaylist_Clicked(object? sender, EventArgs e)
    {
        await SyncDeviceAsync();
    }


    private void ShowActivation(string message)
    {
        MainApplicationLayout.IsVisible = false;
        ActivationPanel.IsVisible = true;
        ActivationStatusLabel.Text = message;

        Dispatcher.Dispatch(() =>
        {
            if (!ActivationPanel.IsVisible)
                return;

            if (string.IsNullOrWhiteSpace(OwnerEmailEntry.Text))
                OwnerEmailEntry.Focus();
            else if (SendRequestButton.IsEnabled)
                SendRequestButton.Focus();
        });
    }
    private void ShowPlayerScreen()
    {
        ActivationPanel.IsVisible = false;
        MainApplicationLayout.IsVisible = true;
        ShowSection("TV");
    }

    private async Task SyncDeviceAsync()
    {
        if (deviceSyncInProgress)
            return;

        deviceSyncInProgress = true;

        RefreshPlaylistButton.IsEnabled = false;
        CopyDeviceIdButton.IsEnabled = false;
        SendRequestButton.IsEnabled = false;

        ActivationActivity.IsVisible = true;
        ActivationActivity.IsRunning = true;

        ActivationDeviceStatusLabel.Text = "CHECKING...";
        ActivationStatusLabel.Text = "Contactăm serverul AMPIPTV...";
        PlaylistStatusLabel.Text = "Se sincronizează cu AMPIPTV...";

        try
        {
            AmpDeviceSyncResult result =
                await AmpDeviceService.ConnectAndSyncAsync(AmpDeviceService.GetOwnerEmail());

            lastDeviceStatus = result.Success
                ? "active"
                : result.DeviceStatus;

            ActivationDeviceStatusLabel.Text = result.DeviceStatus switch
            {
                "pending" => "NOT ACTIVATED",
                "waiting_playlist" => "ACTIVATED • WAITING PLAYLIST",
                "subscription_inactive" => "SUBSCRIPTION INACTIVE",
                "active" => "ACTIVATED",
                _ => "NOT ACTIVATED"
            };

            if (result.Success &&
                !string.IsNullOrWhiteSpace(result.PlaylistPath))
            {
                ShowPlayerScreen();

                PlaylistStatusLabel.Text = "Playlist sincronizat de pe server";

                await LoadPlaylistAsync(result.PlaylistPath);

                lastDeviceStatus = "active";
                return;
            }

            ShowActivation(result.Message);

            PlaylistStatusLabel.Text = result.DeviceStatus switch
            {
                "pending" => "Dispozitivul așteaptă aprobarea administratorului",
                "waiting_playlist" => "Dispozitiv aprobat. Se așteaptă playlistul",
                _ => result.Message
            };

            if (lastDeviceStatus is "pending" or "waiting_playlist")
                StartApprovalPolling();
        }
        catch (Exception ex)
        {
            lastDeviceStatus = "error";

            ActivationDeviceStatusLabel.Text = "CONNECTION ERROR";

            ShowActivation(
                "Nu am putut contacta serverul AMPIPTV: " + ex.Message);

            PlaylistStatusLabel.Text = "Conexiunea cu serverul a eșuat.";
        }
        finally
        {
            deviceSyncInProgress = false;

            RefreshPlaylistButton.IsEnabled = true;
            CopyDeviceIdButton.IsEnabled = true;
            SendRequestButton.IsEnabled = true;

            ActivationActivity.IsRunning = false;
            ActivationActivity.IsVisible = false;
        }
    }
    private void StartApprovalPolling()
    {
        if (approvalPollingCts != null)
            return;

        var cts = new CancellationTokenSource();
        approvalPollingCts = cts;
        _ = PollApprovalAsync(cts);
    }

    private void StopApprovalPolling()
    {
        CancellationTokenSource? cts = approvalPollingCts;
        approvalPollingCts = null;

        if (cts == null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task PollApprovalAsync(CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;

        try
        {
            while (!token.IsCancellationRequested &&
                   (lastDeviceStatus is "pending" or "waiting_playlist"))
            {
                await Task.Delay(TimeSpan.FromSeconds(8), token);

                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    if (!token.IsCancellationRequested)
                        await SyncDeviceAsync();
                });

                if (lastDeviceStatus is not ("pending" or "waiting_playlist"))
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Polling-ul a fost oprit la Ã®nchiderea paginii.
        }
        finally
        {
            if (ReferenceEquals(approvalPollingCts, cts))
                approvalPollingCts = null;
            cts.Dispose();
        }
    }

    private async Task LoadPlaylistAsync(string playlistPath)
    {
        if (!File.Exists(playlistPath))
        {
            allChannels.Clear();
            PopulateCategories();
            ApplyChannelFilter();
            PlayerStatusLabel.Text = "Playlistul nu a fost gÄƒsit Ã®n spaÈ›iul aplicaÈ›iei.";
            PlaylistStatusLabel.Text = "Playlistul trebuie sincronizat din nou.";
            SettingsPlaylistLabel.Text = "Playlistul nu a fost gÄƒsit. SincronizeazÄƒ din nou.";
            return;
        }

        string playlistText = await File.ReadAllTextAsync(playlistPath, Encoding.UTF8);
        List<TvChannel> parsed = ParseM3u(playlistText);

        allChannels.Clear();
        foreach (TvChannel channel in parsed)
        {
            channel.IsFavorite = favoriteKeys.Contains(channel.FavoriteKey);
            allChannels.Add(channel);
        }

        PopulateCategories();
        ApplyChannelFilter();
        _ = LoadChannelLogosAsync(parsed);
        await LoadSavedMediaLibrariesAsync();

        PlaylistStatusLabel.Text = $"{allChannels.Count} canale Ã®ncÄƒrcate";
        SettingsPlaylistLabel.Text = $"Playlist sincronizat: {allChannels.Count} canale.";
        ChannelSubtitleLabel.Text = "SelecteazÄƒ un canal pentru redare pe tot ecranul.";
        PlayerStatusLabel.Text = allChannels.Count > 0
            ? "Alege un canal din listÄƒ pentru a Ã®ncepe redarea."
            : "Playlistul a fost primit, dar nu conÈ›ine canale HTTP/HTTPS valide.";
        PlayerHintLabel.IsVisible = true;
        PlayerHintLabel.Text = allChannels.Count > 0
            ? "AMPIPTV\n\nSelecteazÄƒ un canal pentru redare"
            : "Playlist sincronizat\n\nNu am gÄƒsit canale compatibile Ã®n lista M3U.";
    }

    private static List<TvChannel> ParseM3u(string content)
    {
        var channels = new List<TvChannel>();
        string pendingName = string.Empty;
        string pendingGroup = "FÄƒrÄƒ categorie";
        string pendingLogo = string.Empty;
        string pendingId = string.Empty;

        foreach (string rawLine in content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0)
                continue;

            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                int comma = line.LastIndexOf(',');
                pendingName = comma >= 0 ? line[(comma + 1)..].Trim() : string.Empty;

                pendingName = GetAttribute(line, "tvg-name") is { Length: > 0 } tvgName
                    ? tvgName
                    : pendingName;

                pendingGroup = GetAttribute(line, "group-title");
                if (string.IsNullOrWhiteSpace(pendingGroup))
                    pendingGroup = "FÄƒrÄƒ categorie";

                pendingLogo = GetAttribute(line, "tvg-logo");
                pendingId = GetAttribute(line, "tvg-id");
                continue;
            }

            if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
            {
                pendingGroup = line[8..].Trim();
                if (string.IsNullOrWhiteSpace(pendingGroup))
                    pendingGroup = "FÄƒrÄƒ categorie";
                continue;
            }

            if (line.StartsWith('#'))
                continue;

            if (Uri.TryCreate(line, UriKind.Absolute, out Uri? uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                string name = string.IsNullOrWhiteSpace(pendingName)
                    ? $"Canal {channels.Count + 1}"
                    : pendingName;

                channels.Add(new TvChannel
                {
                    Name = name,
                    Group = pendingGroup,
                    Logo = pendingLogo,
                    Id = pendingId,
                    Url = (
                        string.Equals(pendingId, "TVRCluj.ro", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "TVR Cluj", StringComparison.OrdinalIgnoreCase)
                    )
                        ? "https://tvr-cluj.lg.mncdn.com/tvrcluj/smil:tvrcluj.smil/chunklist_b2300000.m3u8"
                        : uri.AbsoluteUri
                });
            }

            pendingName = string.Empty;
            pendingGroup = "FÄƒrÄƒ categorie";
            pendingLogo = string.Empty;
            pendingId = string.Empty;
        }

        return channels;
    }

    private static string GetAttribute(string line, string attribute)
    {
        Match match = Regex.Match(
            line,
            $"(?:^|\\s){Regex.Escape(attribute)}=\"([^\"]*)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
    }

    private void PopulateCategories()
    {
        updatingCategories = true;
        visibleCategories.Clear();
        visibleCategories.Add(new CategoryItem(AllCategoriesLabel, allChannels.Count));

        var groups = allChannels
            .GroupBy(channel => string.IsNullOrWhiteSpace(channel.Group) ? "FÄƒrÄƒ categorie" : channel.Group.Trim(),
                StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new CategoryItem(group.Key, group.Count()))
            .OrderBy(item => GetCategoryOrder(item.Name))
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase);

        foreach (CategoryItem item in groups)
            visibleCategories.Add(item);

        CategoryItem selected = visibleCategories.FirstOrDefault(item =>
            string.Equals(item.Name, selectedCategory, StringComparison.CurrentCultureIgnoreCase))
            ?? visibleCategories[0];

        selectedCategory = selected.Name;
        CategoriesCollectionView.SelectedItem = selected;
        updatingCategories = false;
    }

    private static int GetCategoryOrder(string group)
    {
        string value = group.ToLowerInvariant();
        if (value.Contains("general")) return 0;
        if (value.Contains("regional")) return 1;
        if (value.Contains("È™tiri") || value.Contains("stiri") || value.Contains("news")) return 2;
        if (value.Contains("sport")) return 3;
        if (value.Contains("film") || value.Contains("movie")) return 4;
        if (value.Contains("desen") || value.Contains("copii") || value.Contains("kids")) return 5;
        return 6;
    }

    private void CategoriesCollectionView_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingCategories || e.CurrentSelection.FirstOrDefault() is not CategoryItem category)
            return;

        selectedCategory = category.Name;
        ApplyChannelFilter();
    }

    private void ApplyChannelFilter()
    {
        string search = ChannelSearchEntry.Text?.Trim() ?? string.Empty;
        IEnumerable<TvChannel> query = allChannels;

        if (currentSection == "Favorites")
        {
            query = query.Where(channel => channel.IsFavorite);
        }
        else if (!string.Equals(selectedCategory, AllCategoriesLabel, StringComparison.CurrentCultureIgnoreCase))
        {
            query = query.Where(channel => string.Equals(
                channel.Group,
                selectedCategory,
                StringComparison.CurrentCultureIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(channel =>
                channel.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                channel.Group.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        List<TvChannel> filtered = query
            .OrderBy(channel => channel.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        visibleChannels.Clear();
        foreach (TvChannel channel in filtered)
            visibleChannels.Add(channel);

        ChannelCountLabel.Text = currentSection == "Favorites"
            ? $"{filtered.Count} favorite"
            : $"{filtered.Count} / {allChannels.Count} canale";

        ChannelTitleLabel.Text = currentSection == "Favorites"
            ? "CANALE FAVORITE"
            : selectedCategory == AllCategoriesLabel ? "TV ÃŽN DIRECT" : selectedCategory.ToUpperInvariant();

        CategorySidebar.IsVisible = currentSection != "Favorites";
    }

    private async Task LoadChannelLogosAsync(List<TvChannel> channels)
    {
        using var semaphore = new SemaphoreSlim(5);

        Task[] tasks = channels
            .Where(channel => !string.IsNullOrWhiteSpace(channel.Logo))
            .Select(async channel =>
            {
                await semaphore.WaitAsync();
                try
                {
                    string? path = await ChannelLogoService.GetLogoPathAsync(channel.Logo);
                    if (path == null || !File.Exists(path))
                        return;

                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        if (allChannels.Contains(channel))
                            channel.LogoImage = ImageSource.FromFile(path);
                    });
                }
                catch
                {
                    // O siglÄƒ indisponibilÄƒ nu trebuie sÄƒ blocheze lista de canale.
                }
                finally
                {
                    semaphore.Release();
                }
            })
            .ToArray();

        await Task.WhenAll(tasks);
    }

    private void ChannelSearch_TextChanged(object? sender, TextChangedEventArgs e)
        => ApplyChannelFilter();

    private void ChannelsCollectionView_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is TvChannel channel)
        {
            PlayChannel(channel);
            if (sender is CollectionView collection)
                collection.SelectedItem = null;
        }
    }

    public bool HandleAndroidRemoteKey(string key)
    {
        // NAVIGARE PE ECRANUL DE ACTIVARE CU TELECOMANDA ANDROID TV.
        if (ActivationPanel.IsVisible)
        {
            bool isUp = string.Equals(key, "Up", StringComparison.OrdinalIgnoreCase);
            bool isDown = string.Equals(key, "Down", StringComparison.OrdinalIgnoreCase);
            bool isSelect = string.Equals(key, "Select", StringComparison.OrdinalIgnoreCase);

            if (isUp || isDown)
            {
                if (OwnerEmailEntry.IsFocused)
                    SendRequestButton.Focus();
                else if (SendRequestButton.IsFocused)
                    OwnerEmailEntry.Focus();
                else if (CopyDeviceIdButton.IsFocused)
                    SendRequestButton.Focus();
                else
                    OwnerEmailEntry.Focus();

                return true;
            }

            if (isSelect)
            {
                if (SendRequestButton.IsFocused)
                    SendRequest_Clicked(SendRequestButton, EventArgs.Empty);
                else if (CopyDeviceIdButton.IsFocused)
                    CopyDeviceId_Clicked(CopyDeviceIdButton, EventArgs.Empty);

                return true;
            }
        }

        // GESTIONAREA EXISTENTA A PLAYERULUI FULLSCREEN
        if (!_videoFullscreen || !PlayerPanel.IsVisible)
            return false;

        if (string.Equals(key, "Up", StringComparison.OrdinalIgnoreCase))
            return ShowChannelOverlay(-1);

        if (string.Equals(key, "Down", StringComparison.OrdinalIgnoreCase))
            return ShowChannelOverlay(1);

        if (string.Equals(key, "Select", StringComparison.OrdinalIgnoreCase))
        {
            if (!ChannelOverlayPanel.IsVisible)
                return false;

            ConfirmChannelOverlaySelection();
            return true;
        }

        if (string.Equals(key, "Back", StringComparison.OrdinalIgnoreCase))
        {
            if (!ChannelOverlayPanel.IsVisible)
                return false;

            HideChannelOverlay();
            return true;
        }

        return false;
    }
    private bool ShowChannelOverlay(int direction)
    {
        if (!_videoFullscreen || !PlayerPanel.IsVisible)
            return false;

        if (!ChannelOverlayPanel.IsVisible)
        {
            List<TvChannel> source = visibleChannels.ToList();

            if (source.Count == 0)
                source = allChannels.ToList();

            if (selectedChannel != null &&
                !source.Any(channel => string.Equals(
                    channel.FavoriteKey,
                    selectedChannel.FavoriteKey,
                    StringComparison.OrdinalIgnoreCase)))
            {
                source = allChannels.ToList();
            }

            if (source.Count == 0)
                return false;

            _channelOverlayChannels.Clear();
            _channelOverlayChannels.AddRange(source);

            int currentIndex = selectedChannel == null
                ? -1
                : _channelOverlayChannels.FindIndex(channel =>
                    string.Equals(
                        channel.FavoriteKey,
                        selectedChannel.FavoriteKey,
                        StringComparison.OrdinalIgnoreCase));

            _channelOverlayIndex = currentIndex >= 0 ? currentIndex : 0;

            ChannelOverlayCollectionView.ItemsSource = _channelOverlayChannels;

            double availableWidth = PlayerVideoArea.Width;

            ChannelOverlayPanel.WidthRequest = availableWidth > 0
                ? Math.Max(180, Math.Min(380, availableWidth - 32))
                : 340;

            ChannelOverlayPanel.IsVisible = true;

            TvChannel current = _channelOverlayChannels[_channelOverlayIndex];

            ChannelOverlayCollectionView.SelectedItem = current;

            ChannelOverlayInfoLabel.Text =
                $"{_channelOverlayIndex + 1} / {_channelOverlayChannels.Count} â€¢ {current.Name}";

            ChannelOverlayCollectionView.ScrollTo(
                current,
                position: ScrollToPosition.Center,
                animate: false);
        }

        if (direction != 0 && _channelOverlayChannels.Count > 1)
        {
            _channelOverlayIndex =
                (_channelOverlayIndex + direction + _channelOverlayChannels.Count)
                % _channelOverlayChannels.Count;

            TvChannel candidate = _channelOverlayChannels[_channelOverlayIndex];

            ChannelOverlayCollectionView.SelectedItem = candidate;

            ChannelOverlayCollectionView.ScrollTo(
                candidate,
                position: ScrollToPosition.Center,
                animate: true);
        }

        return true;
    }

    private void ChannelOverlay_SelectionChanged(
        object? sender,
        SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not TvChannel channel)
            return;

        int index = _channelOverlayChannels.IndexOf(channel);

        if (index < 0)
            return;

        _channelOverlayIndex = index;

        ChannelOverlayInfoLabel.Text =
            $"{index + 1} / {_channelOverlayChannels.Count} â€¢ {channel.Name}";
    }

    private void HideChannelOverlay()
    {
        if (!ChannelOverlayPanel.IsVisible)
            return;

        ChannelOverlayPanel.IsVisible = false;
        ChannelOverlayCollectionView.SelectedItem = null;
    }

    private void ConfirmChannelOverlaySelection()
    {
        TvChannel? channel =
            ChannelOverlayCollectionView.SelectedItem as TvChannel;

        if (channel == null &&
            _channelOverlayIndex >= 0 &&
            _channelOverlayIndex < _channelOverlayChannels.Count)
        {
            channel = _channelOverlayChannels[_channelOverlayIndex];
        }

        HideChannelOverlay();

        if (channel == null)
            return;

        PlayChannel(channel);

        if (_videoFullscreen)
        {
            PlayerTopBar.IsVisible = false;
            PlayerBottomBar.IsVisible = false;

            if (MainApplicationLayout.RowDefinitions.Count > 0)
                MainApplicationLayout.RowDefinitions[0].Height = new GridLength(0);
        }
    }

    private void ToggleFavorite_Clicked(object? sender, EventArgs e)
    {
        if (sender is not Button button || button.CommandParameter is not TvChannel channel)
            return;

        channel.IsFavorite = !channel.IsFavorite;
        if (channel.IsFavorite)
            favoriteKeys.Add(channel.FavoriteKey);
        else
            favoriteKeys.Remove(channel.FavoriteKey);

        SaveFavoriteKeys();
        ApplyChannelFilter();
    }

    private void LoadFavoriteKeys()
    {
        try
        {
            string json = Preferences.Get(FavoritesPreferenceKey, "[]");
            List<string>? saved = JsonSerializer.Deserialize<List<string>>(json);
            favoriteKeys.Clear();
            if (saved != null)
            {
                foreach (string key in saved.Where(value => !string.IsNullOrWhiteSpace(value)))
                    favoriteKeys.Add(key);
            }
        }
        catch
        {
            favoriteKeys.Clear();
        }
    }

    private void SaveFavoriteKeys()
    {
        Preferences.Set(FavoritesPreferenceKey, JsonSerializer.Serialize(favoriteKeys.ToList()));
    }

    private void PlayChannel(TvChannel channel)
    {
        if (!Uri.TryCreate(channel.Url, UriKind.Absolute, out Uri? uri))
        {
            PlayerStatusLabel.Text = "Adresa canalului nu este validÄƒ.";
            return;
        }

        selectedChannel = channel;
        selectedMedia = null;
        ChannelsPanel.IsVisible = false;
        MoviesPanel.IsVisible = false;
        CartoonsPanel.IsVisible = false;
        SettingsPanel.IsVisible = false;
        PlayerPanel.IsVisible = true;
        MainHeader.IsVisible = false;
        if (MainApplicationLayout.RowDefinitions.Count > 0)
            MainApplicationLayout.RowDefinitions[0].Height = new GridLength(0);
        CurrentChannelLabel.Text = channel.Name;
        PlayerStatusLabel.Text = _vlcPlayer == null
            ? "Se iniÈ›ializeazÄƒ suprafaÈ›a video..."
            : "Se conecteazÄƒ la transmisie...";
        PlayerHintLabel.IsVisible = _vlcPlayer == null;

        #if ANDROID
        if (MainActivity.IsAndroidTV && !_videoFullscreen)
            ToggleVideoFullscreen();
#endif
if (_libVLC == null || _vlcPlayer == null)
            return;

        StartSelectedChannel();
    }

    private void StartSelectedChannel()
    {
        if (selectedChannel == null || _libVLC == null || _vlcPlayer == null)
            return;

        if (!Uri.TryCreate(selectedChannel.Url, UriKind.Absolute, out Uri? uri))
        {
            PlayerStatusLabel.Text = "Adresa canalului nu este validÄƒ.";
            PlayerHintLabel.IsVisible = true;
            return;
        }

        try
        {
            _vlcPlayer.Stop();
            _currentMedia?.Dispose();
            _currentMedia = new Media(_libVLC, uri);
            _vlcPlayer.Play(_currentMedia);
            PlayerStatusLabel.Text = "Se conecteazÄƒ la transmisie...";
            PlayerHintLabel.IsVisible = false;
        }
        catch (Exception ex)
        {
            PlayerStatusLabel.Text = "Nu am putut porni canalul: " + ex.Message;
            PlayerHintLabel.IsVisible = true;
        }
    }

    private void PlayPause_Clicked(object? sender, EventArgs e)
    {
        if (_vlcPlayer?.IsPlaying == true)
            _vlcPlayer.Pause();
        else
            _vlcPlayer?.Play();
    }

    private void StopPlayback_Clicked(object? sender, EventArgs e)
    {
        _vlcPlayer?.Stop();
        PlayerHintLabel.IsVisible = true;
        PlayerStatusLabel.Text = selectedChannel != null
            ? $"Redarea canalului {selectedChannel.Name} a fost opritÄƒ."
            : selectedMedia != null
                ? $"Redarea elementului {selectedMedia.Title} a fost opritÄƒ."
                : "Player oprit.";
    }

    // BIBLIOTECI LOCALE: filme si desene animate

    private async Task LoadSavedMediaLibrariesAsync()
    {
#if WINDOWS
        await RestoreWindowsMediaFolderAsync(MoviesFolderTokenKey, isCartoons: false);
        await RestoreWindowsMediaFolderAsync(CartoonsFolderTokenKey, isCartoons: true);
#else
        string movieFolder = Path.Combine(FileSystem.AppDataDirectory, "AMPIPTV_Media", "Movies");
        string cartoonFolder = Path.Combine(FileSystem.AppDataDirectory, "AMPIPTV_Media", "Cartoons");
        await ScanMediaFolderAsync(movieFolder, isCartoons: false);
        await ScanMediaFolderAsync(cartoonFolder, isCartoons: true);
#endif
    }

#if WINDOWS
    private async Task RestoreWindowsMediaFolderAsync(string preferenceKey, bool isCartoons)
    {
        string token = Preferences.Get(preferenceKey, string.Empty);
        if (string.IsNullOrWhiteSpace(token))
            return;

        try
        {
            Windows.Storage.StorageFolder folder =
                await Windows.Storage.AccessCache.StorageApplicationPermissions.FutureAccessList.GetFolderAsync(token);
            await ScanMediaFolderAsync(folder.Path, isCartoons);
        }
        catch
        {
            // Utilizatorul poate selecta din nou folderul daca acesta nu mai este disponibil.
        }
    }
#endif

    private async void AddMoviesFolder_Clicked(object? sender, EventArgs e)
        => await SelectMediaFolderAsync(isCartoons: false);

    private async void AddCartoonsFolder_Clicked(object? sender, EventArgs e)
        => await SelectMediaFolderAsync(isCartoons: true);

    private async Task SelectMediaFolderAsync(bool isCartoons)
    {
#if WINDOWS
        try
        {
            if (Window?.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWindow)
            {
                await DisplayAlertAsync("AMPIPTV", "Nu pot deschide selectorul de foldere Windows.", "OK");
                return;
            }

            var picker = new Windows.Storage.Pickers.FolderPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary
            };
            picker.FileTypeFilter.Add("*");

            IntPtr hwnd = WindowNative.GetWindowHandle(nativeWindow);
            InitializeWithWindow.Initialize(picker, hwnd);

            Windows.Storage.StorageFolder? folder = await picker.PickSingleFolderAsync();
            if (folder == null)
                return;

            string token = Windows.Storage.AccessCache.StorageApplicationPermissions.FutureAccessList.Add(folder);
            Preferences.Set(isCartoons ? CartoonsFolderTokenKey : MoviesFolderTokenKey, token);
            await ScanMediaFolderAsync(folder.Path, isCartoons);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Nu am putut deschide folderul", ex.Message, "OK");
        }
#else
        try
        {
            IEnumerable<FileResult>? files = await FilePicker.Default.PickMultipleAsync(
                new PickOptions { PickerTitle = isCartoons ? "SelecteazÄƒ desene animate" : "SelecteazÄƒ filme" });
            if (files == null)
                return;

            string targetFolder = Path.Combine(
                FileSystem.AppDataDirectory,
                "AMPIPTV_Media",
                isCartoons ? "Cartoons" : "Movies");
            Directory.CreateDirectory(targetFolder);

            foreach (FileResult file in files)
            {
                string extension = Path.GetExtension(file.FileName);
                if (!VideoExtensions.Contains(extension))
                    continue;

                string destination = GetUniqueDestinationPath(targetFolder, file.FileName);
                await using Stream input = await file.OpenReadAsync();
                await using FileStream output = File.Create(destination);
                await input.CopyToAsync(output);
            }

            await ScanMediaFolderAsync(targetFolder, isCartoons);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Nu am putut importa fiÈ™ierele", ex.Message, "OK");
        }
#endif
    }

    private static string GetUniqueDestinationPath(string folder, string fileName)
    {
        string safeName = Path.GetFileName(fileName);
        string destination = Path.Combine(folder, safeName);
        if (!File.Exists(destination))
            return destination;

        string name = Path.GetFileNameWithoutExtension(safeName);
        string extension = Path.GetExtension(safeName);
        int index = 2;
        do
        {
            destination = Path.Combine(folder, $"{name} ({index++}){extension}");
        } while (File.Exists(destination));

        return destination;
    }

    private async Task ScanMediaFolderAsync(string folderPath, bool isCartoons)
    {
        List<string> paths = await Task.Run(() => FindVideoFiles(folderPath, isCartoons));
        List<MediaItem> target = isCartoons ? allCartoonItems : allMovieItems;
        target.Clear();

        foreach (string path in paths)
        {
            try
            {
                var info = new FileInfo(path);
                string extension = info.Extension.TrimStart('.').ToUpperInvariant();
                string parent = info.Directory?.Name ?? string.Empty;
                string size = FormatFileSize(info.Length);
                string details = string.IsNullOrWhiteSpace(parent)
                    ? $"{extension} â€¢ {size}"
                    : $"{parent} â€¢ {extension} â€¢ {size}";

                target.Add(new MediaItem(
                    Path.GetFileNameWithoutExtension(path),
                    path,
                    extension,
                    details));
            }
            catch
            {
                // Ignoram fisierele la care sistemul nu permite accesul.
            }
        }

        if (isCartoons)
            ApplyCartoonFilter();
        else
            ApplyMovieFilter();
    }

    private static List<string> FindVideoFiles(string folderPath, bool isCartoons)
    {
        var result = new List<string>();
        if (!Directory.Exists(folderPath))
            return result;

        var pending = new Stack<string>();
        pending.Push(folderPath);

        while (pending.Count > 0)
        {
            string current = pending.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    if (!VideoExtensions.Contains(Path.GetExtension(file)))
                        continue;

                    string normalizedTitle = Regex.Replace(
                        Path.GetFileNameWithoutExtension(file).ToLowerInvariant(),
                        @"[^a-z0-9]+",
                        " ").Trim();

                    // The Lion King 2 este deja prezent in catalog; nu il adaugam din nou.
                    if (normalizedTitle.Contains("lion king 2", StringComparison.Ordinal) ||
                        normalizedTitle.Contains("lion king ii", StringComparison.Ordinal))
                        continue;

                    // Mufasa ramane in biblioteca Desene animate, nu in Filme.
                    if (!isCartoons && normalizedTitle.Contains("mufasa", StringComparison.Ordinal))
                        continue;

                    result.Add(file);
                }
            }
            catch
            {
                // Un subfolder restrictionat nu opreste scanarea bibliotecii.
            }

            try
            {
                foreach (string directory in Directory.EnumerateDirectories(current))
                {
                    string name = Path.GetFileName(directory);
                    if (!name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
                    {
                        pending.Push(directory);
                    }
                }
            }
            catch
            {
                // Continuam cu urmatorul folder accesibil.
            }
        }

        return result
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static string FormatFileSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.#} {units[unit]}";
    }

    private void MovieSearch_TextChanged(object? sender, TextChangedEventArgs e)
        => ApplyMovieFilter();

    private void CartoonSearch_TextChanged(object? sender, TextChangedEventArgs e)
        => ApplyCartoonFilter();

    private void ApplyMovieFilter()
    {
        string search = MovieSearchEntry?.Text?.Trim() ?? string.Empty;
        visibleMovieItems.Clear();

        IEnumerable<MediaItem> query = allMovieItems;
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(item => item.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                                        item.Details.Contains(search, StringComparison.OrdinalIgnoreCase));

        foreach (MediaItem item in query)
            visibleMovieItems.Add(item);

        MoviesCountLabel.Text = $"{visibleMovieItems.Count} / {allMovieItems.Count} filme";
    }

    private void ApplyCartoonFilter()
    {
        string search = CartoonSearchEntry?.Text?.Trim() ?? string.Empty;
        visibleCartoonItems.Clear();

        IEnumerable<MediaItem> query = allCartoonItems;
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(item => item.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                                        item.Details.Contains(search, StringComparison.OrdinalIgnoreCase));

        foreach (MediaItem item in query)
            visibleCartoonItems.Add(item);

        CartoonsCountLabel.Text = $"{visibleCartoonItems.Count} episoade / {allCartoonItems.Count}";
    }

    private void PlayMovie_Clicked(object? sender, EventArgs e)
    {
        if ((sender as Button)?.CommandParameter is MediaItem item)
            PlayMediaItem(item);
    }

    private void PlayCartoon_Clicked(object? sender, EventArgs e)
    {
        if ((sender as Button)?.CommandParameter is MediaItem item)
            PlayMediaItem(item);
    }

    private void PlayMediaItem(MediaItem item)
    {
        if (!File.Exists(item.FilePath))
        {
            PlayerStatusLabel.Text = "FiÈ™ierul video nu mai este disponibil.";
            return;
        }

        selectedChannel = null;
        selectedMedia = item;
        ChannelsPanel.IsVisible = false;
        MoviesPanel.IsVisible = false;
        CartoonsPanel.IsVisible = false;
        SettingsPanel.IsVisible = false;
        PlayerPanel.IsVisible = true;
        MainHeader.IsVisible = false;
        if (MainApplicationLayout.RowDefinitions.Count > 0)
            MainApplicationLayout.RowDefinitions[0].Height = new GridLength(0);

        CurrentChannelLabel.Text = item.Title;
        PlayerHintLabel.Text = item.Title;
        PlayerHintLabel.IsVisible = _vlcPlayer == null;

        if (_libVLC == null || _vlcPlayer == null)
        {
            PlayerStatusLabel.Text = "Se iniÈ›ializeazÄƒ suprafaÈ›a video...";
            return;
        }

        try
        {
            _vlcPlayer.Stop();
            _currentMedia?.Dispose();
            _currentMedia = new Media(_libVLC, item.FilePath, FromType.FromPath);
            _vlcPlayer.Play(_currentMedia);
            PlayerStatusLabel.Text = "Se deschide fiÈ™ierul video...";
            PlayerHintLabel.IsVisible = false;
        }
        catch (Exception ex)
        {
            PlayerStatusLabel.Text = "Nu am putut reda fiÈ™ierul: " + ex.Message;
            PlayerHintLabel.IsVisible = true;
        }
    }

    // NAVIGARE: TV este ecranul implicit; nu existÄƒ pagina intermediarÄƒ â€žBun venitâ€Â.
    private void ShowSection(string section)
    {
        ExitVideoFullscreen();
        currentSection = section;
        PlayerPanel.IsVisible = false;
        MainHeader.IsVisible = true;
        if (MainApplicationLayout.RowDefinitions.Count > 0)
            MainApplicationLayout.RowDefinitions[0].Height = new GridLength(70);

        ChannelsPanel.IsVisible = section is "TV" or "Favorites";
        MoviesPanel.IsVisible = section == "Movies";
        CartoonsPanel.IsVisible = section == "Cartoons";
        SettingsPanel.IsVisible = section == "Settings";

        if (section == "TV")
        {
            ChannelSubtitleLabel.Text = "Alege un canal pentru redare pe tot ecranul.";
            CategorySidebar.IsVisible = true;
            ChannelsPanel.ColumnDefinitions[0].Width = MainApplicationLayout.Width < 760
                ? new GridLength(132)
                : new GridLength(205);
            ApplyChannelFilter();
        }
        else if (section == "Favorites")
        {
            ChannelSubtitleLabel.Text = "Canalele pe care le-ai marcat cu inimioara.";
            CategorySidebar.IsVisible = false;
            ChannelsPanel.ColumnDefinitions[0].Width = new GridLength(0);
            ApplyChannelFilter();
        }
        else if (section == "Settings")
        {
            SettingsPlaylistLabel.Text = allChannels.Count > 0
                ? $"Playlist sincronizat: {allChannels.Count} canale."
                : "Playlistul nu a fost Ã®ncÄƒ sincronizat.";
        }
    }

    private double GetResponsiveSidebarWidth()
    {
        double width = MainApplicationLayout.Width;
        double height = MainApplicationLayout.Height;

        bool portrait = height > width;
        bool compact = width < 760;

        if (portrait)
            return 104;

        if (compact)
            return 122;

        return 205;
    }

    private void MainApplicationLayout_SizeChanged(object? sender, EventArgs e)
    {
        double width = MainApplicationLayout.Width;
        double height = MainApplicationLayout.Height;

        if (width <= 0 || height <= 0)
            return;

        if (_videoFullscreen)
            return;

        bool portrait = height > width;
        bool compact = width < 760;
        bool veryCompact = width < 430;

        // Bara superioara
        double headerHeight = portrait ? 62 : compact ? 58 : 70;

        MainApplicationLayout.RowDefinitions[0].Height =
            new GridLength(headerHeight);

        MainHeader.Padding = portrait
            ? new Thickness(5, 4)
            : compact
                ? new Thickness(6, 4)
                : new Thickness(10, 7);

        MainHeader.ColumnDefinitions[0].Width =
            compact ? new GridLength(portrait ? 96 : 112) : GridLength.Auto;

        MainHeader.ColumnDefinitions[2].Width =
            compact ? new GridLength(portrait ? 94 : 112) : GridLength.Auto;

        MainHeader.ColumnSpacing = compact ? 5 : 18;

        PlaylistStatusLabel.IsVisible = !compact;

        RefreshPlaylistButton.FontSize = portrait ? 8 : compact ? 9 : 9;
        RefreshPlaylistButton.HeightRequest = portrait ? 26 : 29;
        RefreshPlaylistButton.Padding = portrait
            ? new Thickness(4, 3)
            : new Thickness(7, 4);

        // Panoul TV
        if (ChannelsPanel.ColumnDefinitions.Count > 0)
        {
            ChannelsPanel.ColumnDefinitions[0].Width =
                currentSection == "Favorites"
                    ? new GridLength(0)
                    : new GridLength(GetResponsiveSidebarWidth());
        }

        CategorySidebar.Margin = portrait
            ? new Thickness(5, 7, 3, 7)
            : compact
                ? new Thickness(7, 9, 4, 9)
                : new Thickness(12, 12, 6, 12);

        CategorySidebar.Padding = portrait
            ? new Thickness(5)
            : new Thickness(10);

        ChannelSearchEntry.WidthRequest = -1;

        ChannelSearchEntry.HeightRequest = portrait ? 34 : 38;
        ChannelSearchEntry.FontSize = portrait ? 10 : compact ? 11 : 12;

        ChannelTitleLabel.FontSize = portrait ? 16 : compact ? 18 : 21;
        ChannelSubtitleLabel.FontSize = portrait ? 9 : 11;
        ChannelSubtitleLabel.IsVisible = !portrait;

        ChannelCountLabel.FontSize = portrait ? 9 : 10;

        // Bibliotecile video
        MoviesPanel.Padding = portrait
            ? new Thickness(10)
            : compact
                ? new Thickness(14)
                : new Thickness(22);

        CartoonsPanel.Padding = portrait
            ? new Thickness(10)
            : compact
                ? new Thickness(14)
                : new Thickness(22);

        SettingsPanel.Padding = portrait
            ? new Thickness(12)
            : compact
                ? new Thickness(16)
                : new Thickness(24);

        MovieSearchEntry.HeightRequest = portrait ? 35 : 40;
        CartoonSearchEntry.HeightRequest = portrait ? 35 : 40;

        MovieSearchEntry.FontSize = portrait ? 10 : 12;
        CartoonSearchEntry.FontSize = portrait ? 10 : 12;

        MoviesCountLabel.FontSize = portrait ? 9 : 11;
        CartoonsCountLabel.FontSize = portrait ? 9 : 11;

        // Numarul de coloane se adapteaza la latimea ecranului
        int columns = portrait ? 2 : compact ? 3 : 4;

        if (MoviesCollectionView.ItemsLayout is GridItemsLayout movieLayout)
            movieLayout.Span = columns;

        if (CartoonsCollectionView.ItemsLayout is GridItemsLayout cartoonLayout)
            cartoonLayout.Span = columns;
    }
    private void Home_Clicked(object? sender, EventArgs e) => ShowSection("TV");
    private void OpenTV_Clicked(object? sender, EventArgs e) => ShowSection("TV");
    private void OpenMovies_Clicked(object? sender, EventArgs e) => ShowSection("Movies");
    private void OpenCartoons_Clicked(object? sender, EventArgs e) => ShowSection("Cartoons");
    private void OpenFavorites_Clicked(object? sender, EventArgs e) => ShowSection("Favorites");
    private void OpenSettings_Clicked(object? sender, EventArgs e) => ShowSection("Settings");

    private void PlayerVideo_DoubleTapped(object? sender, TappedEventArgs e)
    {
        ToggleVideoFullscreen();
    }

    private void ToggleVideoFullscreen()
    {
        if (!PlayerPanel.IsVisible)
            return;

        if (_videoFullscreen)
        {
            ExitVideoFullscreen();
            return;
        }

#if WINDOWS
        try
        {
            AppWindow? appWindow = GetNativeAppWindow();
            if (appWindow == null)
            {
                PlayerStatusLabel.Text = "Nu pot activa ecranul complet pentru aceastÄƒ fereastrÄƒ.";
                return;
            }

            _windowWasMaximizedBeforeVideoFullscreen =
                appWindow.Presenter is OverlappedPresenter presenter &&
                presenter.State == OverlappedPresenterState.Maximized;

            appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        catch (Exception ex)
        {
            PlayerStatusLabel.Text = "Nu am putut activa ecranul complet: " + ex.Message;
            return;
        }
#endif

        _headerHeightBeforeVideoFullscreen = MainApplicationLayout.RowDefinitions[0].Height;
        MainApplicationLayout.RowDefinitions[0].Height = new GridLength(0);

        PlayerTopBar.IsVisible = false;
        PlayerBottomBar.IsVisible = false;
        _videoFullscreen = true;
    }

    private void ExitVideoFullscreen()
    {
        if (ChannelOverlayPanel.IsVisible)
            HideChannelOverlay();
        if (!_videoFullscreen)
            return;

#if WINDOWS
        try
        {
            AppWindow? appWindow = GetNativeAppWindow();
            if (appWindow != null)
            {
                appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                if (_windowWasMaximizedBeforeVideoFullscreen &&
                    appWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.Maximize();
                }
            }
        }
        catch
        {
            // Restabilim interfaÈ›a chiar dacÄƒ Windows refuzÄƒ schimbarea presenterului.
        }
#endif

        MainApplicationLayout.RowDefinitions[0].Height = _headerHeightBeforeVideoFullscreen;

        PlayerTopBar.IsVisible = true;
        PlayerBottomBar.IsVisible = true;
        _videoFullscreen = false;
    }

#if WINDOWS
    private AppWindow? GetNativeAppWindow()
    {
        if (Window?.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWindow)
            return null;

        IntPtr hwnd = WindowNative.GetWindowHandle(nativeWindow);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        return AppWindow.GetFromWindowId(windowId);
    }
#endif

    private void BackFromPlayer_Clicked(object? sender, EventArgs e)
    {
        ExitVideoFullscreen();
        _vlcPlayer?.Stop();
        PlayerPanel.IsVisible = false;
        MainHeader.IsVisible = true;
        if (MainApplicationLayout.RowDefinitions.Count > 0)
            MainApplicationLayout.RowDefinitions[0].Height = new GridLength(70);

        if (currentSection == "TV" || currentSection == "Favorites")
            ChannelsPanel.IsVisible = true;
        else
            ShowSection(currentSection);
    }

    protected override bool OnBackButtonPressed()
    {
        if (ChannelOverlayPanel.IsVisible)
        {
            HideChannelOverlay();
            return true;
        }
        if (_videoFullscreen)
        {
            ExitVideoFullscreen();
            return true;
        }

        if (PlayerPanel.IsVisible)
        {
            BackFromPlayer_Clicked(this, EventArgs.Empty);
            return true;
        }

        if (currentSection != "TV")
        {
            ShowSection("TV");
            return true;
        }

        return base.OnBackButtonPressed();
    }

    private sealed class CategoryItem
    {
        public string Name { get; }
        public int Count { get; }
        public string CountText => Count.ToString();

        public CategoryItem(string name, int count)
        {
            Name = name;
            Count = count;
        }
    }

    private sealed class MediaItem
    {
        public string Title { get; }
        public string FilePath { get; }
        public string ExtensionLabel { get; }
        public string Details { get; }

        public MediaItem(string title, string filePath, string extensionLabel, string details)
        {
            Title = title;
            FilePath = filePath;
            ExtensionLabel = extensionLabel;
            Details = details;
        }
    }

    private sealed class TvChannel : INotifyPropertyChanged
    {
        private ImageSource? logoImage;
        private bool isFavorite;

        public string Name { get; init; } = string.Empty;
        public string Group { get; init; } = string.Empty;
        public string Logo { get; init; } = string.Empty;
        public string Id { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        public string FavoriteKey => !string.IsNullOrWhiteSpace(Id) ? Id : $"{Group}|{Name}";
        public string FavoriteGlyph => IsFavorite ? "â™¥" : "â™¡";

        public bool IsFavorite
        {
            get => isFavorite;
            set
            {
                if (isFavorite == value)
                    return;

                isFavorite = value;
                OnPropertyChanged(nameof(IsFavorite));
                OnPropertyChanged(nameof(FavoriteGlyph));
            }
        }

        public ImageSource? LogoImage
        {
            get => logoImage;
            set
            {
                if (logoImage == value)
                    return;

                logoImage = value;
                OnPropertyChanged(nameof(LogoImage));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}










