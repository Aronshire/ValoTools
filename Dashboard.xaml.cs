using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ValoTools.Services;

namespace ValoTools;

public partial class Dashboard : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private enum UpdateUiState
    {
        Idle,
        Checking,
        UpToDate,
        Downloading,
        Ready,
        Failed,
        Verifying,
        InstallFailed
    }

    private enum AgentUiState
    {
        Preparing,
        Ready,
        OwnedLoaded,
        Watching,
        Stopped,
        LoadFailed,
        OwnedRetry,
        MonitorCustom
    }

    private static readonly CubicEase EaseOut = new() { EasingMode = EasingMode.EaseOut };
    public static readonly DependencyProperty AnimatedScrollOffsetProperty = DependencyProperty.Register(
        nameof(AnimatedScrollOffset), typeof(double), typeof(Dashboard),
        new PropertyMetadata(0d, (owner, args) =>
        {
            var dashboard = (Dashboard)owner;
            dashboard.AgentScroll?.ScrollToVerticalOffset((double)args.NewValue);
        }));

    public double AnimatedScrollOffset
    {
        get => (double)GetValue(AnimatedScrollOffsetProperty);
        set => SetValue(AnimatedScrollOffsetProperty, value);
    }

    private readonly AgentCatalog _catalog = new();
    private readonly RiotClient _riot = new();
    private readonly DiscordPresenceService _discordPresence;
    private readonly ObservableCollection<Agent> _visibleAgents = [];
    private List<Agent> _allAgents = [];
    private Agent? _selectedAgent;
    private CancellationTokenSource? _monitorCancellation;
    private string? _lastMessage;
    private double _scrollTarget;
    private bool _activityActive;
    private string _selectedRole = "";
    private readonly CancellationTokenSource _presenceCancellation = new();
    private readonly CancellationTokenSource _updateCancellation = new();
    private readonly UpdateService _updates = new();
    private AvailableUpdate? _availableUpdate;
    private string? _installerPath;
    private bool _updateCheckRunning;
    private UpdateUiState _updateUiState = UpdateUiState.Idle;
    private int _updateDownloadPercent;
    private string _updateErrorMessage = "";
    private AgentUiState _agentUiState = AgentUiState.Preparing;
    private int _ownedAgentsCount;
    private string _agentErrorDetail = "";
    private string? _lastMonitorRegion;
    private bool _lastMonitorIsError;
    private ValorantPresence? _latestPresence;
    private bool _suppressLanguageEvent;
    private bool _ownershipCheckRunning;
    private string? _ownershipLoadedPlayerId;
    private string? _lastPresenceName;
    private DateTime _nextOwnershipCheckUtc;
    private CancellationTokenSource? _liveLoadoutsCancellation;
    private string? _currentLiveMatchId;
    private List<LivePlayerLoadout> _livePlayers = [];
    private LivePlayerLoadout? _selectedLivePlayer;
    private bool _defaultArsenalLoaded;
    private CancellationTokenSource? _chatListCancellation;
    private CancellationTokenSource? _chatHistoryCancellation;
    private string _currentChatPlayerId = "";
    private List<RiotChatConversation> _chatConversations = [];
    private CancellationTokenSource? _discordPresenceCancellation;
    private bool _discordPresenceEnabled;
    private bool _autoApplyAgentLoadouts = true;
    private Agent? _selectedLoadoutAgent;
    private OwnedCosmeticsSnapshot? _ownedCosmetics;
    private string? _ownedCosmeticsPlayerId;
    private readonly SemaphoreSlim _ownedCosmeticsLock = new(1, 1);
    private WeaponPickerOptions? _activePickerOptions;
    private PickerSkinItem? _activePickerSkin;
    private PickerChromaItem? _activePickerChroma;
    private PickerBuddyItem? _activePickerBuddy;
    private readonly HashSet<string> _backgroundAppliedPregameLoadouts = new(StringComparer.OrdinalIgnoreCase);
    private bool _backgroundPregameSyncRunning;

    public Dashboard()
    {
        InitializeComponent();
        AgentItems.ItemsSource = _visibleAgents;
        _discordPresence = new DiscordPresenceService(_riot, () => _allAgents);
        _discordPresence.StatusChanged += DiscordPresence_StatusChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        SyncLanguageSelectorButtons();
        ApplyLocalizedDynamicTexts();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AnimateEntrance();
        VersionText.Text = $"v{UpdateService.CurrentVersion.ToString(3)}";
        _autoApplyAgentLoadouts = SettingsStore.LoadAutoApplyAgentLoadouts();
        UpdateAutoApplyToggleVisual();
        RefreshAgentLoadoutStatusSummary();
        if (UpdateService.IsInstalled()) _ = WatchForUpdatesAsync();
        _ = WatchValorantPresenceAsync(_presenceCancellation.Token);
        await LoadAgentsAsync();
        _discordPresenceEnabled = SettingsStore.LoadDiscordPresenceEnabled();
        UpdateDiscordPresenceButton();
        if (_discordPresenceEnabled) StartDiscordPresence();
    }

    private void SyncLanguageSelectorButtons()
    {
        _suppressLanguageEvent = true;
        try
        {
            switch (Loc.Instance.CurrentLanguage)
            {
                case AppLanguage.En: LangEnButton.IsChecked = true; break;
                case AppLanguage.De: LangDeButton.IsChecked = true; break;
                case AppLanguage.Ru: LangRuButton.IsChecked = true; break;
                default: LangTrButton.IsChecked = true; break;
            }
        }
        finally
        {
            _suppressLanguageEvent = false;
        }
    }

    private void LanguageChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressLanguageEvent || sender is not RadioButton { Tag: string tag }) return;
        Loc.Instance.CurrentLanguage = Loc.ParseOrDetect(tag);
    }

    private void OnLanguageChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        SyncLanguageSelectorButtons();
        ApplyLocalizedDynamicTexts();

        foreach (var agent in _allAgents)
            agent.RefreshLocalization();

        if (_discordPresenceEnabled)
            _discordPresenceCancellation?.Cancel();

        if (LoadoutsPage.Visibility == Visibility.Visible || _defaultArsenalLoaded || _selectedLivePlayer is not null)
            _ = DisplayArsenalAsync(_selectedLivePlayer, animate: false, CancellationToken.None);

        if (_selectedLoadoutAgent is not null)
        {
            UpdateSelectedLoadoutAgentHeader();
            if (AgentLoadoutsPage.Visibility == Visibility.Visible)
                _ = RenderSelectedAgentPresetArsenalAsync(animate: false);
        }
        RefreshAgentLoadoutStatusSummary();

        if (MessagesPage.Visibility == Visibility.Visible)
            _ = LoadChatConversationsAsync();
    }

    private void ApplyLocalizedDynamicTexts()
    {
        RefreshUpdateCardText();
        ShowValorantPresence(_latestPresence);
        UpdateDiscordPresenceButton();

        StartButton.Content = _monitorCancellation is null
            ? Loc.Get("Agents_BtnStart")
            : Loc.Get("Agents_BtnStop");

        SelectedRole.Text = _selectedAgent is null
            ? Loc.Get("Agents_SelectPrompt")
            : ToCurrentCultureUpper(Loc.TranslateRole(_selectedAgent.Role));

        AgentCount.Text = _allAgents.Count == 0
            ? $"— {Loc.Format("Agents_CountSingle", "").Trim()}"
            : Loc.Format("Agents_CountFormat", _visibleAgents.Count, _allAgents.Count);

        RefreshAgentFooterAndStatus();

        if (_currentLiveMatchId is null)
        {
            LoadoutStatusText.Text = Loc.Get("Skins_WaitMatch");
            SelectedLivePlayerText.Text = Loc.Get("Skins_SelectPlayer");
        }
        else if (_livePlayers.Count > 0)
        {
            LoadoutStatusText.Text = Loc.Format("Skins_MatchActive", _livePlayers.Count);
        }

        if (MessagesPage.Visibility != Visibility.Visible && _chatConversations.Count == 0)
        {
            ChatPageStatusText.Text = Loc.Get("Chat_StatusNotLoaded");
            ChatListStatusText.Text = Loc.Get("Chat_WaitingChats");
            ChatListEmptyText.Text = Loc.Get("Chat_EmptyList");
            SelectedConversationText.Text = Loc.Get("Chat_SelectPerson");
            ChatMessagesEmptyText.Text = Loc.Get("Chat_SelectFromLeft");
        }
    }

    private void RefreshUpdateCardText()
    {
        var version = _availableUpdate?.Version.ToString(3) ?? "";
        switch (_updateUiState)
        {
            case UpdateUiState.Idle:
                UpdateText.Text = Loc.Get("Update_IdleHint");
                UpdateButton.Content = Loc.Get("Update_BtnCheck");
                break;
            case UpdateUiState.Checking:
                UpdateText.Text = Loc.Get("Update_Checking");
                UpdateButton.Content = Loc.Get("Update_BtnChecking");
                break;
            case UpdateUiState.UpToDate:
                UpdateText.Text = Loc.Get("Update_UpToDate");
                UpdateButton.Content = Loc.Get("Update_BtnCheck");
                break;
            case UpdateUiState.Downloading:
                UpdateText.Text = Loc.Format("Update_Downloading", version, _updateDownloadPercent);
                UpdateButton.Content = Loc.Get("Update_BtnDownloading");
                break;
            case UpdateUiState.Ready:
                UpdateText.Text = Loc.Format("Update_ReadyToInstall", version);
                UpdateButton.Content = Loc.Get("Update_BtnInstall");
                break;
            case UpdateUiState.Failed:
                UpdateText.Text = Loc.Get("Update_CheckFailed");
                UpdateButton.Content = Loc.Get("Update_BtnRetry");
                break;
            case UpdateUiState.Verifying:
                UpdateText.Text = Loc.Get("Update_VerifyingInstaller");
                break;
            case UpdateUiState.InstallFailed:
                UpdateText.Text = Loc.Format("Update_InstallFailed", _updateErrorMessage);
                UpdateButton.Content = Loc.Get("Update_BtnInstall");
                break;
        }
    }

    private void RefreshAgentFooterAndStatus()
    {
        RegionText.Text = _lastMonitorRegion is null
            ? (_lastMonitorIsError ? Loc.Get("Agents_RegionError") : Loc.Get("Agents_RegionWaiting"))
            : Loc.Format("Agents_RegionValue", _lastMonitorRegion);

        switch (_agentUiState)
        {
            case AgentUiState.Preparing:
                DetailText.Text = Loc.Get("Agents_DetailLoading");
                SetStatus(Loc.Get("Agents_StatusPreparing"), "#36B7C1");
                break;
            case AgentUiState.Ready:
                DetailText.Text = Loc.Get("Agents_DetailReady");
                SetStatus(Loc.Get("Agents_StatusReady"), "#36B7C1");
                break;
            case AgentUiState.OwnedLoaded:
                DetailText.Text = Loc.Format("Agents_DetailOwnedLoaded", _ownedAgentsCount, _allAgents.Count);
                SetStatus(Loc.Get("Agents_StatusLoaded"), "#36B7C1");
                break;
            case AgentUiState.Watching:
                SetStatus(Loc.Get("Agents_StatusWatching"), "#36B7C1");
                break;
            case AgentUiState.Stopped:
                DetailText.Text = Loc.Get("Agents_DetailStopped");
                SetStatus(Loc.Get("Agents_StatusStopped"), "#D9B979");
                break;
            case AgentUiState.LoadFailed:
                DetailText.Text = Loc.Format("Agents_DetailLoadFailed", _agentErrorDetail);
                SetStatus(Loc.Get("Agents_StatusConnError"), "#E46B75");
                break;
            case AgentUiState.OwnedRetry:
                DetailText.Text = Loc.Format("Agents_DetailOwnedRetry", _agentErrorDetail);
                break;
            case AgentUiState.MonitorCustom:
                break;
        }
    }

    private static string ToCurrentCultureUpper(string value)
    {
        var culture = Loc.Instance.CurrentLanguage switch
        {
            AppLanguage.Tr => CultureInfo.GetCultureInfo("tr-TR"),
            AppLanguage.De => CultureInfo.GetCultureInfo("de-DE"),
            AppLanguage.Ru => CultureInfo.GetCultureInfo("ru-RU"),
            _ => CultureInfo.InvariantCulture
        };
        return value.ToUpper(culture);
    }

    private void DiscordRpcToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _discordPresenceEnabled = !_discordPresenceEnabled;
        SettingsStore.SaveDiscordPresenceEnabled(_discordPresenceEnabled);
        UpdateDiscordPresenceButton();
        if (_discordPresenceEnabled) StartDiscordPresence();
        else _discordPresenceCancellation?.Cancel();
    }

    private void StartDiscordPresence()
    {
        if (_discordPresenceCancellation is not null) return;
        var cancellation = new CancellationTokenSource();
        _discordPresenceCancellation = cancellation;
        _ = RunDiscordPresenceAsync(cancellation);
    }

    private async Task RunDiscordPresenceAsync(CancellationTokenSource cancellation)
    {
        try { await Task.Run(() => _discordPresence.RunAsync(cancellation.Token)); }
        finally
        {
            if (ReferenceEquals(_discordPresenceCancellation, cancellation))
            {
                _discordPresenceCancellation = null;
                if (_discordPresenceEnabled && !Dispatcher.HasShutdownStarted) StartDiscordPresence();
            }
            cancellation.Dispose();
        }
    }

    private void UpdateDiscordPresenceButton()
    {
        DiscordRpcToggleButton.Tag = _discordPresenceEnabled ? "On" : "Off";
        DiscordRpcToggleButton.ToolTip = _discordPresenceEnabled
            ? Loc.Get("Discord_TooltipDisable") : Loc.Get("Discord_TooltipEnable");
        DiscordRpcToggleButton.ApplyTemplate();
        if (DiscordRpcToggleButton.Template.FindName("SwitchTrack", DiscordRpcToggleButton) is Border switchTrack)
        {
            var targetColor = (Color)ColorConverter.ConvertFromString(
                _discordPresenceEnabled ? "#26777C" : "#25292F");
            var trackBrush = switchTrack.Background as SolidColorBrush;
            if (trackBrush is null || trackBrush.IsFrozen)
            {
                trackBrush = trackBrush?.Clone() ?? new SolidColorBrush(targetColor);
                switchTrack.Background = trackBrush;
            }
            if (IsLoaded)
                trackBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetColor,
                    TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
            else
                trackBrush.Color = targetColor;
        }
        if (DiscordRpcToggleButton.Template.FindName("SwitchThumb", DiscordRpcToggleButton) is Ellipse thumb)
        {
            var thumbTransform = thumb.RenderTransform as TranslateTransform;
            if (thumbTransform is null || thumbTransform.IsFrozen)
            {
                thumbTransform = thumbTransform?.Clone() ?? new TranslateTransform();
                thumb.RenderTransform = thumbTransform;
            }
            var targetOffset = _discordPresenceEnabled ? 24d : 0d;
            if (IsLoaded)
                thumbTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetOffset,
                    TimeSpan.FromMilliseconds(240)) { EasingFunction = EaseOut });
            else
                thumbTransform.X = targetOffset;
        }
        DiscordRpcStatusText.Text = _discordPresenceEnabled
            ? Loc.Get("Discord_StatusSearching") : Loc.Get("Discord_StatusOff");
        DiscordRpcStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            _discordPresenceEnabled ? "#83D8DE" : "#777A82"));
        DiscordRpcDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            _discordPresenceEnabled ? "#D9B979" : "#777A82"));
    }

    private void DiscordPresence_StatusChanged(DiscordPresenceUpdate update)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_discordPresenceEnabled)
            {
                UpdateDiscordPresenceButton();
                return;
            }
            DiscordRpcStatusText.Text = update.Status;
            DiscordRpcStatusText.ToolTip = update.Preview;
            DiscordRpcStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                update.IsConnected ? "#83D8DE" : "#D9B979"));
            DiscordRpcDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                update.IsConnected ? "#36B7C1" : "#D9B979"));
        });
    }

    private async Task WatchForUpdatesAsync()
    {
        while (!_updateCancellation.IsCancellationRequested && _installerPath is null)
        {
            await CheckForUpdatesAsync();
            if (_installerPath is not null) break;
            try { await Task.Delay(TimeSpan.FromMinutes(30), _updateCancellation.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        if (_updateCheckRunning) return;
        _updateCheckRunning = true;
        _updateUiState = UpdateUiState.Checking;
        RefreshUpdateCardText();
        UpdateButton.IsEnabled = false;
        try
        {
            _availableUpdate = await _updates.CheckAsync(_updateCancellation.Token);
            if (_availableUpdate is null)
            {
                _updateUiState = UpdateUiState.UpToDate;
                RefreshUpdateCardText();
                UpdateButton.IsEnabled = true;
                return;
            }

            _updateDownloadPercent = 0;
            _updateUiState = UpdateUiState.Downloading;
            RefreshUpdateCardText();
            var progress = new Progress<int>(percent =>
            {
                if (!_updateCancellation.IsCancellationRequested)
                {
                    _updateDownloadPercent = percent;
                    _updateUiState = UpdateUiState.Downloading;
                    RefreshUpdateCardText();
                }
            });
            _installerPath = await _updates.DownloadAsync(_availableUpdate, progress, _updateCancellation.Token);
            _updateUiState = UpdateUiState.Ready;
            RefreshUpdateCardText();
            UpdateButton.IsEnabled = true;
        }
        catch (OperationCanceledException) when (_updateCancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_updateCancellation.IsCancellationRequested) return;
            _updateUiState = UpdateUiState.Failed;
            RefreshUpdateCardText();
            UpdateButton.IsEnabled = true;
        }
        finally { _updateCheckRunning = false; }
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null || _installerPath is null)
        {
            await CheckForUpdatesAsync();
            return;
        }

        if (_monitorCancellation is not null && MessageBox.Show(this,
                Loc.Get("Update_ConfirmBody"), Loc.Get("Update_ConfirmTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            UpdateButton.IsEnabled = false;
            _updateUiState = UpdateUiState.Verifying;
            RefreshUpdateCardText();
            var verifiedPath = await _updates.DownloadAsync(_availableUpdate, null, _updateCancellation.Token);
            UpdateService.StartInstaller(verifiedPath);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _updateErrorMessage = ex.Message;
            _updateUiState = UpdateUiState.InstallFailed;
            RefreshUpdateCardText();
            UpdateButton.IsEnabled = true;
        }
    }

    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var dark = 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        // Windows 11 rounded corners (DWMWCP_ROUND = 2) and dark subtle border (#252830 -> BGR 0x00302825)
        var cornerPreference = 2;
        DwmSetWindowAttribute(hwnd, 33, ref cornerPreference, sizeof(int));
        var borderColor = 0x00302825;
        DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(int));
        UpdateWindowChromeState();
    }

    private void Window_StateChanged(object sender, EventArgs e) => UpdateWindowChromeState();

    private void UpdateWindowChromeState()
    {
        if (WindowRoot is null || MaximizeRestoreGlyph is null) return;
        if (WindowState == WindowState.Maximized)
        {
            WindowRoot.Margin = new Thickness(7);
            MaximizeRestoreGlyph.Text = "❐";
        }
        else
        {
            WindowRoot.Margin = new Thickness(0);
            MaximizeRestoreGlyph.Text = "▢";
        }
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestoreWindow_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAgentsAsync();

    private async Task LoadAgentsAsync()
    {
        try
        {
            var previousOwnership = _allAgents.ToDictionary(agent => agent.Id, agent => agent.IsOwned,
                StringComparer.OrdinalIgnoreCase);
            _allAgents = await _catalog.GetAgentsAsync();
            foreach (var agent in _allAgents)
            {
                if (previousOwnership.TryGetValue(agent.Id, out var isOwned)) agent.IsOwned = isOwned;
                agent.HasLoadoutPreset = AgentLoadoutStore.HasPreset(agent.Id);
            }
            LoadoutAgentItems.ItemsSource = _allAgents;
            _ownershipLoadedPlayerId = null;
            AgentCount.Text = Loc.Format("Agents_CountSingle", _allAgents.Count);
            RefreshAgents();
            var saved = _selectedAgent?.Id ?? SettingsStore.LoadAgentId();
            SelectAgent(_allAgents.FirstOrDefault(a => a.Id == saved));
            if (_selectedAgent is { IsOwned: false })
                SelectAgent(_allAgents.FirstOrDefault(a => a.IsOwned));
            StartButton.IsEnabled = _selectedAgent is { IsOwned: true };
            _agentUiState = AgentUiState.Ready;
            RefreshAgentFooterAndStatus();
        }
        catch (Exception ex)
        {
            _agentErrorDetail = ex.Message;
            _agentUiState = AgentUiState.LoadFailed;
            RefreshAgentFooterAndStatus();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHint is not null)
            SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        RefreshAgents();
    }

    private void RoleFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton role)
            _selectedRole = role.Tag as string ?? "";
        RefreshAgents();
    }

    private void RefreshAgents()
    {
        if (SearchBox is null) return;
        var query = SearchBox.Text.Trim();
        _visibleAgents.Clear();
        foreach (var agent in _allAgents.Where(a =>
                     (string.IsNullOrEmpty(_selectedRole) || string.Equals(a.Role, _selectedRole, StringComparison.OrdinalIgnoreCase))
                     && a.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
            _visibleAgents.Add(agent);
        AgentCount.Text = Loc.Format("Agents_CountFormat", _visibleAgents.Count, _allAgents.Count);
        if (EmptyAgentsText is not null)
            EmptyAgentsText.Visibility = _allAgents.Count > 0 && _visibleAgents.Count == 0
                ? Visibility.Visible : Visibility.Collapsed;
        if (AgentScroll is not null)
        {
            BeginAnimation(AnimatedScrollOffsetProperty, null);
            AnimatedScrollOffset = 0;
            _scrollTarget = 0;
        }
    }

    private void Agent_Click(object sender, RoutedEventArgs e)
    {
        if (_monitorCancellation is null && sender is Button { Tag: Agent { IsOwned: true } agent }) SelectAgent(agent);
    }

    private void SelectAgent(Agent? agent)
    {
        if (agent is null) return;
        foreach (var item in _allAgents) item.IsSelected = item == agent;
        _selectedAgent = agent;
        SelectedName.Text = agent.Name.ToUpperInvariant();
        SelectedRole.Text = ToCurrentCultureUpper(Loc.TranslateRole(agent.Role));
        SelectedRoleIcon.Source = Uri.TryCreate(agent.RoleIconUrl, UriKind.Absolute, out var roleUri)
            ? new BitmapImage(roleUri) : null;
        PreviousPortrait.Source = SelectedPortrait.Source;
        PreviousPortrait.Opacity = PreviousPortrait.Source is null ? 0 : 1;
        SelectedPortrait.Source = Uri.TryCreate(agent.PortraitUrl, UriKind.Absolute, out var uri)
            ? new BitmapImage(uri) : null;
        AnimateSelection();
        SettingsStore.SaveAgentId(agent.Id);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_monitorCancellation is not null)
        {
            _monitorCancellation.Cancel();
            _monitorCancellation = null;
            AgentItems.IsEnabled = true;
            StartButton.Content = Loc.Get("Agents_BtnStart");
            SetActivity(false);
            _agentUiState = AgentUiState.Stopped;
            RefreshAgentFooterAndStatus();
            return;
        }
        if (_selectedAgent is null) return;
        var cancellation = new CancellationTokenSource();
        _monitorCancellation = cancellation;
        AgentItems.IsEnabled = false;
        StartButton.Content = Loc.Get("Agents_BtnStop");
        SetActivity(true);
        _agentUiState = AgentUiState.Watching;
        RefreshAgentFooterAndStatus();
        var monitor = new MatchMonitor(_riot, _selectedAgent, Report);
        try { await monitor.RunAsync(cancellation.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            if (_monitorCancellation == cancellation)
            {
                _monitorCancellation = null;
                AgentItems.IsEnabled = true;
                StartButton.Content = Loc.Get("Agents_BtnStart");
                SetActivity(false);
                _agentUiState = AgentUiState.Stopped;
                RefreshAgentFooterAndStatus();
            }
            cancellation.Dispose();
        }
    }

    private void Report(MonitorUpdate update)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.Invoke(() =>
        {
            _agentUiState = AgentUiState.MonitorCustom;
            _lastMonitorRegion = update.Region;
            _lastMonitorIsError = update.IsError;
            if (update.Message != _lastMessage)
            {
                DetailText.Text = update.Message;
                _lastMessage = update.Message;
            }
            RegionText.Text = update.Region is null
                ? update.IsError ? Loc.Get("Agents_RegionError") : Loc.Get("Agents_RegionWaiting")
                : Loc.Format("Agents_RegionValue", update.Region);
            SetStatus(update.Status, update.IsError ? "#E46B75" : "#36B7C1");
        });
    }

    private async Task WatchValorantPresenceAsync(CancellationToken cancellationToken)
    {
        var pollDelaySeconds = 1;
        while (!cancellationToken.IsCancellationRequested)
        {
            var presenceDetected = false;
            try
            {
                var presence = await _riot.GetValorantPresenceAsync(cancellationToken);
                if (!cancellationToken.IsCancellationRequested)
                {
                    presenceDetected = presence is not null;
                    var displayName = presence?.DisplayName;
                    if (presence is null)
                    {
                        _lastPresenceName = null;
                        _ownershipLoadedPlayerId = null;
                        _ownedCosmeticsPlayerId = null;
                        _ownedCosmetics = null;
                        _nextOwnershipCheckUtc = DateTime.MinValue;
                    }
                    if (presence is not null && _lastPresenceName is not null &&
                        !string.Equals(_lastPresenceName, displayName, StringComparison.OrdinalIgnoreCase))
                    {
                        _ownershipLoadedPlayerId = null;
                        _ownedCosmeticsPlayerId = null;
                        _ownedCosmetics = null;
                        _nextOwnershipCheckUtc = DateTime.MinValue;
                    }
                    if (presence is not null) _lastPresenceName = displayName;
                    ShowValorantPresence(presence);
                    if (presence is not null)
                    {
                        _ = RefreshOwnedAgentsAsync(cancellationToken);
                        _ = EnsureOwnedCosmeticsLoadedAsync(forceRefresh: false);
                        if (_autoApplyAgentLoadouts && _monitorCancellation is null && AgentLoadoutStore.CountPresets() > 0)
                            _ = TryBackgroundPregameLoadoutSyncAsync(cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch
            {
                if (!cancellationToken.IsCancellationRequested)
                    ShowValorantPresence(null);
            }

            var delay = presenceDetected
                ? TimeSpan.FromSeconds(2.5)
                : TimeSpan.FromSeconds(pollDelaySeconds);
            pollDelaySeconds = presenceDetected ? 1 : Math.Min(pollDelaySeconds * 2, 8);
            try { await Task.Delay(delay, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void ShowAgentsPage_Click(object sender, RoutedEventArgs e)
    {
        CancelChatRequests();
        WeaponPickerOverlay.Visibility = Visibility.Collapsed;
        _liveLoadoutsCancellation?.Cancel();
        _liveLoadoutsCancellation?.Dispose();
        _liveLoadoutsCancellation = null;
        AgentsPage.Visibility = Visibility.Visible;
        AgentLoadoutsPage.Visibility = Visibility.Collapsed;
        LoadoutsPage.Visibility = Visibility.Collapsed;
        MessagesPage.Visibility = Visibility.Collapsed;
        SetActiveNavigation(AgentNavButton);
    }

    private async void ShowAgentLoadoutsPage_Click(object sender, RoutedEventArgs e)
    {
        CancelChatRequests();
        _liveLoadoutsCancellation?.Cancel();
        _liveLoadoutsCancellation?.Dispose();
        _liveLoadoutsCancellation = null;
        AgentsPage.Visibility = Visibility.Collapsed;
        AgentLoadoutsPage.Visibility = Visibility.Visible;
        LoadoutsPage.Visibility = Visibility.Collapsed;
        MessagesPage.Visibility = Visibility.Collapsed;
        SetActiveNavigation(AgentLoadoutsNavButton);

        foreach (var agent in _allAgents)
            agent.HasLoadoutPreset = AgentLoadoutStore.HasPreset(agent.Id);
        LoadoutAgentItems.ItemsSource = _allAgents;
        RefreshAgentLoadoutStatusSummary();

        var initialAgent = _selectedLoadoutAgent ?? _selectedAgent ?? _allAgents.FirstOrDefault();
        if (initialAgent is not null)
            await SelectLoadoutAgentAsync(initialAgent, animate: true);
        _ = EnsureOwnedCosmeticsLoadedAsync(forceRefresh: false);
    }

    private void ShowLoadoutsPage_Click(object sender, RoutedEventArgs e)
    {
        CancelChatRequests();
        WeaponPickerOverlay.Visibility = Visibility.Collapsed;
        AgentsPage.Visibility = Visibility.Collapsed;
        AgentLoadoutsPage.Visibility = Visibility.Collapsed;
        LoadoutsPage.Visibility = Visibility.Visible;
        MessagesPage.Visibility = Visibility.Collapsed;
        SetActiveNavigation(MatchLoadoutsNavButton);
        _liveLoadoutsCancellation?.Cancel();
        _liveLoadoutsCancellation?.Dispose();
        _liveLoadoutsCancellation = new CancellationTokenSource();
        _ = WatchLiveLoadoutsAsync(_liveLoadoutsCancellation.Token);
    }

    private async void ShowMessagesPage_Click(object sender, RoutedEventArgs e)
    {
        WeaponPickerOverlay.Visibility = Visibility.Collapsed;
        _liveLoadoutsCancellation?.Cancel();
        _liveLoadoutsCancellation?.Dispose();
        _liveLoadoutsCancellation = null;
        AgentsPage.Visibility = Visibility.Collapsed;
        AgentLoadoutsPage.Visibility = Visibility.Collapsed;
        LoadoutsPage.Visibility = Visibility.Collapsed;
        MessagesPage.Visibility = Visibility.Visible;
        SetActiveNavigation(MessagesNavButton);
        await LoadChatConversationsAsync();
    }

    private void SetActiveNavigation(Button activeButton)
    {
        foreach (var button in new[] { AgentNavButton, AgentLoadoutsNavButton, MatchLoadoutsNavButton, MessagesNavButton })
        {
            var isActive = ReferenceEquals(button, activeButton);
            button.Background = isActive
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#142629"))
                : Brushes.Transparent;
            button.BorderBrush = isActive
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#235E64"))
                : Brushes.Transparent;
            if (button.Content is StackPanel { Children.Count: >= 2 } stack &&
                stack.Children[0] is TextBlock icon && stack.Children[1] is TextBlock label)
            {
                icon.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                    isActive ? "#36B7C1" : "#8A9196"));
                label.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                    isActive ? "#F4F5F6" : "#A8ADB3"));
            }
        }
    }

    private void CancelChatRequests()
    {
        var listCancellation = _chatListCancellation;
        _chatListCancellation = null;
        listCancellation?.Cancel();
        listCancellation?.Dispose();

        var historyCancellation = _chatHistoryCancellation;
        _chatHistoryCancellation = null;
        historyCancellation?.Cancel();
        historyCancellation?.Dispose();
    }

    private async void RefreshChatsButton_Click(object sender, RoutedEventArgs e) =>
        await LoadChatConversationsAsync();

    private async Task LoadChatConversationsAsync()
    {
        _chatListCancellation?.Cancel();
        _chatListCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _chatListCancellation = cancellation;

        _chatHistoryCancellation?.Cancel();
        _chatHistoryCancellation?.Dispose();
        _chatHistoryCancellation = null;
        _currentChatPlayerId = "";
        _chatConversations = [];
        ChatConversationItems.ItemsSource = null;
        ChatMessageItems.ItemsSource = null;
        ChatListEmptyText.Text = Loc.Get("Chat_LoadingList");
        ChatListEmptyText.Visibility = Visibility.Visible;
        ChatListStatusText.Text = Loc.Get("Chat_ReadingLocal");
        ChatPageStatusText.Text = Loc.Get("Chat_StatusLoadingList");
        ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
        SelectedConversationText.Text = Loc.Get("Chat_SelectPerson");
        SelectedConversationDetailText.Text = "";
        ChatMessagesEmptyText.Text = Loc.Get("Chat_SelectFromLeft");
        ChatMessagesEmptyText.Visibility = Visibility.Visible;

        try
        {
            var overview = await _riot.GetChatConversationsAsync(cancellation.Token);
            if (!ReferenceEquals(_chatListCancellation, cancellation)) return;

            _currentChatPlayerId = overview.CurrentPlayerId;
            _chatConversations = overview.Conversations.ToList();
            ChatConversationItems.ItemsSource = _chatConversations;
            ChatListEmptyText.Text = _chatConversations.Count == 0 ? Loc.Get("Chat_EmptyList") : "";
            ChatListEmptyText.Visibility = _chatConversations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ChatListStatusText.Text = _chatConversations.Count == 0
                ? Loc.Get("Chat_NoConversationHint")
                : Loc.Get("Chat_SelectToLoadHint");
            ChatPageStatusText.Text = Loc.Format("Chat_CountConversations", _chatConversations.Count);
            ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#36B7C1"));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[CHAT] Conversation list failed: {ex.GetType().Name}.");
            ChatListEmptyText.Text = Loc.Get("Chat_ListFailed");
            ChatListEmptyText.Visibility = Visibility.Visible;
            ChatListStatusText.Text = Loc.Get("Chat_EnsureRiotOpen");
            ChatPageStatusText.Text = Loc.Get("Chat_StatusListFailed");
            ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
        }
        finally
        {
            if (ReferenceEquals(_chatListCancellation, cancellation)) _chatListCancellation = null;
            cancellation.Dispose();
        }
    }

    private async void ChatConversation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RiotChatConversation conversation }) return;

        foreach (var item in _chatConversations)
            item.IsSelected = ReferenceEquals(item, conversation);
        ChatConversationItems.Items.Refresh();

        _chatHistoryCancellation?.Cancel();
        _chatHistoryCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _chatHistoryCancellation = cancellation;
        ChatMessageItems.ItemsSource = null;
        ChatMessagesEmptyText.Text = Loc.Get("Chat_LoadingMessages");
        ChatMessagesEmptyText.Visibility = Visibility.Visible;
        SelectedConversationText.Text = conversation.DisplayName;
        SelectedConversationDetailText.Text = conversation.Subtitle;
        ChatPageStatusText.Text = Loc.Get("Chat_StatusLoadingMessages");
        ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));

        try
        {
            var messages = await _riot.GetChatHistoryAsync(
                conversation.Id, _currentChatPlayerId, cancellation.Token);
            if (!ReferenceEquals(_chatHistoryCancellation, cancellation)) return;

            ChatMessageItems.ItemsSource = messages;
            ChatMessagesEmptyText.Text = Loc.Get("Chat_EmptyMessages");
            ChatMessagesEmptyText.Visibility = messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ChatPageStatusText.Text = Loc.Format("Chat_CountMessages", messages.Count);
            ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#36B7C1"));
            if (messages.Count > 0) ChatMessagesScroll.ScrollToEnd();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[CHAT] Message history failed: {ex.GetType().Name}.");
            ChatMessagesEmptyText.Text = Loc.Get("Chat_MessagesFailed");
            ChatMessagesEmptyText.Visibility = Visibility.Visible;
            ChatPageStatusText.Text = Loc.Get("Chat_StatusMessagesFailed");
            ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
        }
        finally
        {
            if (ReferenceEquals(_chatHistoryCancellation, cancellation)) _chatHistoryCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task WatchLiveLoadoutsAsync(CancellationToken cancellationToken)
    {
        if (_currentLiveMatchId is null && !_defaultArsenalLoaded)
            await DisplayArsenalAsync(null, animate: true, cancellationToken);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var context = await _riot.GetContextAsync(cancellationToken);
                var matchId = context is null ? null : await _riot.GetCurrentGameMatchIdAsync(context, cancellationToken);
                if (string.IsNullOrWhiteSpace(matchId))
                {
                    var hadActiveMatch = _currentLiveMatchId is not null;
                    _currentLiveMatchId = null;
                    _selectedLivePlayer = null;
                    _livePlayers = [];
                    BluePlayerItems.ItemsSource = null;
                    RedPlayerItems.ItemsSource = null;
                    LiveTeamsPanel.Visibility = Visibility.Collapsed;
                    NoLiveMatchBanner.Visibility = Visibility.Visible;
                    SelectedPlayerHeaderBadge.Visibility = Visibility.Collapsed;
                    LoadoutStatusText.Text = Loc.Get("Skins_WaitMatch");
                    LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
                    if (hadActiveMatch || !_defaultArsenalLoaded)
                        await DisplayArsenalAsync(null, animate: hadActiveMatch, cancellationToken);
                }
                else if (!string.Equals(matchId, _currentLiveMatchId, StringComparison.OrdinalIgnoreCase))
                {
                    LoadoutStatusText.Text = Loc.Get("Skins_MatchLoading");
                    LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
                    var players = await _riot.GetLivePlayerLoadoutsAsync(context!, matchId, cancellationToken);
                    if (players is { Count: > 0 })
                    {
                        Dictionary<string, (string GameName, string TagLine)> names;
                        try { names = await _riot.GetPlayerNamesAsync(context!, players.Select(player => player.PlayerId).ToArray(), cancellationToken); }
                        catch { names = new(StringComparer.OrdinalIgnoreCase); }
                        _currentLiveMatchId = matchId;
                        _livePlayers = players.Select(player =>
                        {
                            var name = names.GetValueOrDefault(player.PlayerId, (GameName: "", TagLine: ""));
                            var agent = _allAgents.FirstOrDefault(item =>
                                string.Equals(item.Id, player.AgentId, StringComparison.OrdinalIgnoreCase));
                            return player with
                            {
                                GameName = name.GameName,
                                TagLine = name.TagLine,
                                AgentName = agent?.Name ?? Loc.Get("Skins_UnknownAgent"),
                                AgentIconUrl = agent?.IconUrl
                            };
                        }).ToList();

                        var bluePlayers = _livePlayers.Where(player =>
                            player.Team.Equals("Blue", StringComparison.OrdinalIgnoreCase)).ToList();
                        var redPlayers = _livePlayers.Where(player =>
                            player.Team.Equals("Red", StringComparison.OrdinalIgnoreCase)).ToList();
                        if (bluePlayers.Count == 0 && redPlayers.Count == 0)
                        {
                            var splitIndex = (_livePlayers.Count + 1) / 2;
                            bluePlayers = _livePlayers.Take(splitIndex).ToList();
                            redPlayers = _livePlayers.Skip(splitIndex).ToList();
                        }

                        BluePlayerItems.ItemsSource = bluePlayers;
                        RedPlayerItems.ItemsSource = redPlayers;
                        RedTeamRow.Visibility = redPlayers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                        NoLiveMatchBanner.Visibility = Visibility.Collapsed;
                        LiveTeamsPanel.Visibility = Visibility.Visible;

                        var selectedPlayer = _livePlayers.FirstOrDefault(player =>
                            string.Equals(player.PlayerId, context!.PlayerId, StringComparison.OrdinalIgnoreCase)) ?? _livePlayers[0];
                        await SelectLivePlayerAsync(selectedPlayer, cancellationToken);
                        LoadoutStatusText.Text = Loc.Format("Skins_MatchActive", _livePlayers.Count);
                        LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#36B7C1"));
                    }
                    else
                    {
                        LoadoutStatusText.Text = Loc.Get("Skins_MatchPreparing");
                        LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (HttpRequestException ex)
            {
                LoadoutStatusText.Text = Loc.Format("Skins_HttpError", (int?)ex.StatusCode ?? 0);
                LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E46B75"));
            }
            catch (Exception ex)
            {
                LoadoutStatusText.Text = Loc.Format("Skins_Error", ex.Message);
                LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E46B75"));
            }

            try { await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async void LivePlayer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LivePlayerLoadout player }) return;
        if (ReferenceEquals(_selectedLivePlayer, player)) return;
        await SelectLivePlayerAsync(player, CancellationToken.None);
    }

    private async Task SelectLivePlayerAsync(LivePlayerLoadout player, CancellationToken cancellationToken)
    {
        _selectedLivePlayer = player;
        foreach (var item in _livePlayers)
            item.IsSelected = ReferenceEquals(item, player);

        var isRed = player.Team.Equals("Red", StringComparison.OrdinalIgnoreCase);
        SelectedLivePlayerText.Text = player.DisplayName;
        SelectedLiveAgentText.Text = $"•  {player.AgentName}";
        SelectedLiveAgentText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            isRed ? "#EB8888" : "#83D8DE"));
        SelectedPlayerHeaderBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            isRed ? "#25191C" : "#142629"));
        SelectedPlayerHeaderBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            isRed ? "#493034" : "#235E64"));
        SelectedLivePlayerIcon.Source = Uri.TryCreate(player.AgentIconUrl, UriKind.Absolute, out var iconUri)
            ? new BitmapImage(iconUri)
            : null;
        SelectedPlayerHeaderBadge.Visibility = Visibility.Visible;

        await DisplayArsenalAsync(player, animate: true, cancellationToken);
    }

    private async Task DisplayArsenalAsync(LivePlayerLoadout? player, bool animate, CancellationToken cancellationToken)
    {
        try
        {
            var arsenal = await LiveLoadoutCatalog.DescribeArsenalAsync(player, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;

            SidearmLoadoutItems.ItemsSource = arsenal.Sidearms;
            SmgLoadoutItems.ItemsSource = arsenal.Smgs;
            ShotgunLoadoutItems.ItemsSource = arsenal.Shotguns;
            MeleeLoadoutItems.ItemsSource = arsenal.Melee;
            RifleLoadoutItems.ItemsSource = arsenal.Rifles;
            SniperLoadoutItems.ItemsSource = arsenal.Snipers;
            HeavyLoadoutItems.ItemsSource = arsenal.Heavies;
            _defaultArsenalLoaded = player is null;

            var targetOpacity = player is null ? 0.86 : 1.0;
            if (animate)
            {
                ArsenalColumnsGrid.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.45, targetOpacity, TimeSpan.FromMilliseconds(230)) { EasingFunction = EaseOut });
                if (ArsenalColumnsGrid.RenderTransform is TranslateTransform translate)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty,
                        new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = EaseOut });
                }
            }
            else
            {
                ArsenalColumnsGrid.BeginAnimation(OpacityProperty, null);
                ArsenalColumnsGrid.Opacity = targetOpacity;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception)
        {
            if (player is not null)
                LoadoutStatusText.Text = Loc.Get("Skins_CatalogError");
        }
    }

    private async Task RefreshOwnedAgentsAsync(CancellationToken cancellationToken)
    {
        if (_allAgents.Count == 0 || _ownershipLoadedPlayerId is not null || _ownershipCheckRunning || DateTime.UtcNow < _nextOwnershipCheckUtc) return;
        _ownershipCheckRunning = true;
        try
        {
            var context = await _riot.GetContextAsync(cancellationToken);
            if (context is null || context.PlayerId == _ownershipLoadedPlayerId) return;

            var ownedIds = await _riot.GetOwnedAgentIdsAsync(context, cancellationToken);
            foreach (var agent in _allAgents) agent.IsOwned = ownedIds.Contains(agent.Id);
            _ownershipLoadedPlayerId = context.PlayerId;
            _nextOwnershipCheckUtc = DateTime.MinValue;
            if (_selectedAgent is { IsOwned: false })
                SelectAgent(_allAgents.FirstOrDefault(a => a.IsOwned));
            StartButton.IsEnabled = _selectedAgent is { IsOwned: true };
            _ownedAgentsCount = ownedIds.Count;
            if (_monitorCancellation is null)
            {
                _agentUiState = AgentUiState.OwnedLoaded;
                RefreshAgentFooterAndStatus();
            }
            RefreshAgents();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _nextOwnershipCheckUtc = DateTime.UtcNow.AddSeconds(30);
            _agentErrorDetail = ex switch
            {
                HttpRequestException { StatusCode: { } statusCode } =>
                    $"HTTP {(int)statusCode} {statusCode}",
                JsonException => Loc.Get("Agents_UnexpectedJson"),
                _ => ex.Message
            };
            if (_monitorCancellation is null)
            {
                _agentUiState = AgentUiState.OwnedRetry;
                RefreshAgentFooterAndStatus();
            }
        }
        finally { _ownershipCheckRunning = false; }
    }

    private void ShowValorantPresence(ValorantPresence? presence)
    {
        _latestPresence = presence;
        SidebarStatusText.Text = presence is null
            ? Loc.Get("Conn_WaitingGame")
            : Loc.Get("Conn_ValorantDetected");
        SidebarStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            presence is null ? "#A8ADB3" : "#83D8DE"));
        ConnectionDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            presence is null ? "#777A82" : "#36B7C1"));
        PlayerIdentityText.Text = presence?.DisplayName ??
            (presence is null ? Loc.Get("Conn_SearchingSession") : Loc.Get("Conn_LoadingPlayerName"));
        PlayerIdentityText.ToolTip = presence?.DisplayName;
        PlayerIdentityText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            presence?.DisplayName is null ? "#6E737B" : "#F4F5F6"));
    }

    private void SetStatus(string text, string hex)
    {
        if (StatusText.Text != text)
        {
            StatusText.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(240))
            { EasingFunction = EaseOut });
        }
        StatusText.Text = text;
        StatusDot.Fill = (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;
        StatusHalo.Stroke = StatusDot.Fill;
    }

    private void AnimateEntrance()
    {
        MainStage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(520))
        { EasingFunction = EaseOut });
        ((TranslateTransform)MainStage.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(600)) { EasingFunction = EaseOut });
    }

    private void AnimateSelection()
    {
        PreviousPortrait.BeginAnimation(OpacityProperty,
            new DoubleAnimation(PreviousPortrait.Opacity, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = EaseOut });
        SelectedPortrait.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(440)) { EasingFunction = EaseOut });
        ((TranslateTransform)SelectedPortrait.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(22, 0, TimeSpan.FromMilliseconds(500)) { EasingFunction = EaseOut });
        SelectedName.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = EaseOut });
        ((TranslateTransform)SelectedName.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(9, 0, TimeSpan.FromMilliseconds(350)) { EasingFunction = EaseOut });
    }

    private void SetActivity(bool active)
    {
        if (_activityActive == active) return;
        _activityActive = active;
        var lineTransform = (TranslateTransform)ActivityLine.RenderTransform;
        var haloTransform = (ScaleTransform)StatusHalo.RenderTransform;
        if (active)
        {
            ActivityLine.Opacity = 0.9;
            lineTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-240, Math.Max(ActualWidth, 1000), TimeSpan.FromSeconds(2.1))
                { RepeatBehavior = RepeatBehavior.Forever });
            StatusHalo.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.65, 0, TimeSpan.FromSeconds(1.4))
                { RepeatBehavior = RepeatBehavior.Forever });
            haloTransform.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.7, 1.75, TimeSpan.FromSeconds(1.4))
                { RepeatBehavior = RepeatBehavior.Forever });
            haloTransform.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.7, 1.75, TimeSpan.FromSeconds(1.4))
                { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            lineTransform.BeginAnimation(TranslateTransform.XProperty, null);
            ActivityLine.Opacity = 0;
            StatusHalo.BeginAnimation(OpacityProperty, null);
            StatusHalo.Opacity = 0;
            haloTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            haloTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }
    }

    private void AgentScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (AgentScroll.ScrollableHeight <= 0) return;
        if (Math.Abs(_scrollTarget - AgentScroll.VerticalOffset) > 250)
            _scrollTarget = AgentScroll.VerticalOffset;
        _scrollTarget = Math.Clamp(_scrollTarget - e.Delta * 0.8, 0, AgentScroll.ScrollableHeight);
        BeginAnimation(AnimatedScrollOffsetProperty,
            new DoubleAnimation(AgentScroll.VerticalOffset, _scrollTarget, TimeSpan.FromMilliseconds(300))
            { EasingFunction = EaseOut });
        e.Handled = true;
    }

    private void AutoApplyLoadoutToggle_Click(object sender, RoutedEventArgs e)
    {
        _autoApplyAgentLoadouts = !_autoApplyAgentLoadouts;
        SettingsStore.SaveAutoApplyAgentLoadouts(_autoApplyAgentLoadouts);
        UpdateAutoApplyToggleVisual();
    }

    private void UpdateAutoApplyToggleVisual()
    {
        if (AutoApplyLoadoutToggleButton is null) return;
        AutoApplyLoadoutToggleButton.Tag = _autoApplyAgentLoadouts ? "On" : "Off";
        AutoApplyLoadoutToggleButton.ApplyTemplate();
        if (AutoApplyLoadoutToggleButton.Template.FindName("SwitchTrack", AutoApplyLoadoutToggleButton) is Border switchTrack)
        {
            var targetColor = (Color)ColorConverter.ConvertFromString(
                _autoApplyAgentLoadouts ? "#26777C" : "#25292F");
            var trackBrush = switchTrack.Background as SolidColorBrush;
            if (trackBrush is null || trackBrush.IsFrozen)
            {
                trackBrush = trackBrush?.Clone() ?? new SolidColorBrush(targetColor);
                switchTrack.Background = trackBrush;
            }
            if (IsLoaded)
                trackBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetColor,
                    TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
            else
                trackBrush.Color = targetColor;
        }
        if (AutoApplyLoadoutToggleButton.Template.FindName("SwitchThumb", AutoApplyLoadoutToggleButton) is Ellipse thumb)
        {
            var thumbTransform = thumb.RenderTransform as TranslateTransform;
            if (thumbTransform is null || thumbTransform.IsFrozen)
            {
                thumbTransform = thumbTransform?.Clone() ?? new TranslateTransform();
                thumb.RenderTransform = thumbTransform;
            }
            var targetOffset = _autoApplyAgentLoadouts ? 24d : 0d;
            if (IsLoaded)
                thumbTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetOffset,
                    TimeSpan.FromMilliseconds(240)) { EasingFunction = EaseOut });
            else
                thumbTransform.X = targetOffset;
        }
    }

    private void RefreshAgentLoadoutStatusSummary()
    {
        if (AgentLoadoutStatusText is null) return;
        var count = AgentLoadoutStore.CountPresets();
        AgentLoadoutStatusText.Text = Loc.Format("Loadout_StatusSummary", count);
        AgentLoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            count > 0 ? "#36B7C1" : "#777A82"));
    }

    private void SetAgentLoadoutFeedback(string text, string dotHex)
    {
        AgentLoadoutStatusText.Text = text;
        AgentLoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dotHex));
    }

    private async Task TryBackgroundPregameLoadoutSyncAsync(CancellationToken cancellationToken)
    {
        if (_backgroundPregameSyncRunning) return;
        _backgroundPregameSyncRunning = true;
        try
        {
            var context = await _riot.GetContextAsync(cancellationToken);
            if (context is null) return;

            var localLoopState = await _riot.GetLocalSessionLoopStateAsync(context.PlayerId, cancellationToken);
            if (string.Equals(localLoopState, "INGAME", StringComparison.OrdinalIgnoreCase))
                return;

            var matchId = await _riot.GetPregameMatchIdAsync(context, cancellationToken);
            if (string.IsNullOrWhiteSpace(matchId)) return;
            var state = await _riot.GetPregameStateAsync(context, matchId, cancellationToken);
            if (state is null || state.Phase != "character_select_active" ||
                state.PlayerSelectionState != "locked" || string.IsNullOrWhiteSpace(state.CharacterId))
                return;

            var key = $"{matchId}:{state.CharacterId}";
            if (_backgroundAppliedPregameLoadouts.Contains(key)) return;

            var preset = AgentLoadoutStore.GetPreset(state.CharacterId);
            if (preset is null)
            {
                _backgroundAppliedPregameLoadouts.Add(key);
                return;
            }

            await _riot.SetPlayerPersonalizationAsync(
                context,
                preset.Guns,
                preset.ActiveExpressionsRawJson,
                preset.SpraysRawJson,
                preset.IdentityRawJson,
                cancellationToken);
            _backgroundAppliedPregameLoadouts.Add(key);

            var agentName = _allAgents.FirstOrDefault(a =>
                string.Equals(a.Id, state.CharacterId, StringComparison.OrdinalIgnoreCase))?.Name ?? "Agent";
            SetAgentLoadoutFeedback(Loc.Format("Loadout_AppliedOk", agentName), "#36B7C1");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[AGENT LOADOUT] Background pregame sync failed: {ex.GetType().Name}.");
        }
        finally
        {
            _backgroundPregameSyncRunning = false;
        }
    }

    private async Task EnsureOwnedCosmeticsLoadedAsync(bool forceRefresh)
    {
        if (!forceRefresh && _ownedCosmetics is not null) return;
        await _ownedCosmeticsLock.WaitAsync(_presenceCancellation.Token);
        try
        {
            var context = await _riot.GetContextAsync(_presenceCancellation.Token);
            if (context is null) return;
            if (!forceRefresh && _ownedCosmetics is not null &&
                string.Equals(_ownedCosmeticsPlayerId, context.PlayerId, StringComparison.OrdinalIgnoreCase))
                return;

            _ownedCosmetics = await _riot.GetOwnedCosmeticsAsync(context, _presenceCancellation.Token);
            _ownedCosmeticsPlayerId = context.PlayerId;
        }
        catch (OperationCanceledException) when (_presenceCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[AGENT LOADOUT] Could not read owned cosmetics: {ex.GetType().Name}.");
        }
        finally
        {
            _ownedCosmeticsLock.Release();
        }
    }

    private async void LoadoutAgent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Agent agent }) return;
        if (ReferenceEquals(_selectedLoadoutAgent, agent)) return;
        await SelectLoadoutAgentAsync(agent, animate: true);
    }

    private async Task SelectLoadoutAgentAsync(Agent agent, bool animate)
    {
        _selectedLoadoutAgent = agent;
        foreach (var item in _allAgents)
            item.IsLoadoutAgentSelected = ReferenceEquals(item, agent);

        UpdateSelectedLoadoutAgentHeader();
        await RenderSelectedAgentPresetArsenalAsync(animate);
    }

    private void UpdateSelectedLoadoutAgentHeader()
    {
        if (_selectedLoadoutAgent is null) return;
        LoadoutSelectedAgentName.Text = ToCurrentCultureUpper(_selectedLoadoutAgent.Name);
        LoadoutSelectedAgentIcon.Source = Uri.TryCreate(_selectedLoadoutAgent.IconUrl, UriKind.Absolute, out var iconUri)
            ? new BitmapImage(iconUri)
            : null;

        var preset = AgentLoadoutStore.GetPreset(_selectedLoadoutAgent.Id);
        var customizedCount = preset?.Guns.Count ?? 0;
        LoadoutSelectedAgentSummary.Text = customizedCount > 0
            ? Loc.Format("Loadout_PresetCountHint", customizedCount)
            : Loc.Get("Loadout_NoPresetHint");
        ApplyAgentLoadoutNowButton.IsEnabled = customizedCount > 0;
        ResetAgentLoadoutButton.IsEnabled = customizedCount > 0;
    }

    private async Task RenderSelectedAgentPresetArsenalAsync(bool animate)
    {
        if (_selectedLoadoutAgent is null) return;
        try
        {
            var preset = AgentLoadoutStore.GetPreset(_selectedLoadoutAgent.Id);
            var arsenal = await LiveLoadoutCatalog.DescribePresetArsenalAsync(preset, _presenceCancellation.Token);
            PresetSidearmItems.ItemsSource = arsenal.Sidearms;
            PresetSmgItems.ItemsSource = arsenal.Smgs;
            PresetShotgunItems.ItemsSource = arsenal.Shotguns;
            PresetMeleeItems.ItemsSource = arsenal.Melee;
            PresetRifleItems.ItemsSource = arsenal.Rifles;
            PresetSniperItems.ItemsSource = arsenal.Snipers;
            PresetHeavyItems.ItemsSource = arsenal.Heavies;

            if (animate)
            {
                PresetArsenalGrid.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.45, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = EaseOut });
                if (PresetArsenalGrid.RenderTransform is TranslateTransform translate)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty,
                        new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
                }
            }
        }
        catch (Exception)
        {
            SetAgentLoadoutFeedback(Loc.Get("Skins_CatalogError"), "#E46B75");
        }
    }

    private async void CaptureInGameLoadout_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLoadoutAgent is null) return;
        CaptureInGameLoadoutButton.IsEnabled = false;
        try
        {
            var context = await _riot.GetContextAsync(_presenceCancellation.Token);
            if (context is null)
            {
                SetAgentLoadoutFeedback(Loc.Get("Loadout_NeedValorant"), "#D9B979");
                return;
            }

            var snapshot = await _riot.GetPlayerPersonalizationAsync(context, _presenceCancellation.Token);
            AgentLoadoutStore.SaveSnapshotAsPreset(_selectedLoadoutAgent.Id, snapshot);
            _selectedLoadoutAgent.HasLoadoutPreset = true;
            UpdateSelectedLoadoutAgentHeader();
            await RenderSelectedAgentPresetArsenalAsync(animate: true);
            SetAgentLoadoutFeedback(Loc.Format("Loadout_CapturedOk", _selectedLoadoutAgent.Name), "#36B7C1");
        }
        catch (Exception ex)
        {
            SetAgentLoadoutFeedback(Loc.Format("Loadout_ActionFailed", ex.Message), "#E46B75");
        }
        finally
        {
            CaptureInGameLoadoutButton.IsEnabled = true;
        }
    }

    private async void ApplyAgentLoadoutNow_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLoadoutAgent is null) return;
        var preset = AgentLoadoutStore.GetPreset(_selectedLoadoutAgent.Id);
        if (preset is null) return;

        ApplyAgentLoadoutNowButton.IsEnabled = false;
        try
        {
            var context = await _riot.GetContextAsync(_presenceCancellation.Token);
            if (context is null)
            {
                SetAgentLoadoutFeedback(Loc.Get("Loadout_NeedValorant"), "#D9B979");
                return;
            }

            await _riot.SetPlayerPersonalizationAsync(
                context,
                preset.Guns,
                preset.ActiveExpressionsRawJson,
                preset.SpraysRawJson,
                preset.IdentityRawJson,
                _presenceCancellation.Token);
            SetAgentLoadoutFeedback(Loc.Format("Loadout_AppliedOk", _selectedLoadoutAgent.Name), "#36B7C1");
        }
        catch (Exception ex)
        {
            SetAgentLoadoutFeedback(Loc.Format("Loadout_ActionFailed", ex.Message), "#E46B75");
        }
        finally
        {
            UpdateSelectedLoadoutAgentHeader();
        }
    }

    private async void ResetAgentLoadout_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLoadoutAgent is null) return;
        AgentLoadoutStore.DeletePreset(_selectedLoadoutAgent.Id);
        _selectedLoadoutAgent.HasLoadoutPreset = false;
        UpdateSelectedLoadoutAgentHeader();
        await RenderSelectedAgentPresetArsenalAsync(animate: true);
        SetAgentLoadoutFeedback(Loc.Format("Loadout_ResetOk", _selectedLoadoutAgent.Name), "#D9B979");
    }

    private async void PresetWeaponSlot_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLoadoutAgent is null || sender is not Button { Tag: WeaponSkinSlot slot }) return;
        await OpenWeaponPickerAsync(slot.WeaponId);
    }

    private async Task OpenWeaponPickerAsync(string weaponId)
    {
        if (_selectedLoadoutAgent is null) return;
        await EnsureOwnedCosmeticsLoadedAsync(forceRefresh: false);

        var preset = AgentLoadoutStore.GetPreset(_selectedLoadoutAgent.Id);
        var options = await LiveLoadoutCatalog.GetWeaponPickerOptionsAsync(
            weaponId, _ownedCosmetics, preset, _presenceCancellation.Token);
        if (options is null || options.Skins.Count == 0) return;

        _activePickerOptions = options;
        PickerWeaponTitle.Text = options.WeaponLabel;
        PickerOwnershipSubtitle.Text = options.FilteredByOwnership
            ? Loc.Format("Loadout_PickerOwnedMode", options.Skins.Count)
            : Loc.Get("Loadout_PickerPreviewMode");
        PickerOwnershipSubtitle.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            options.FilteredByOwnership ? "#83D8DE" : "#D9B979"));

        PickerSearchBox.Text = "";
        PickerSearchHint.Visibility = Visibility.Visible;
        PickerSkinItems.ItemsSource = options.Skins;

        var isMelee = string.Equals(weaponId, "2f59173c-4bed-b6c3-2191-dea9b58be9c7", StringComparison.OrdinalIgnoreCase);
        PickerBuddySectionHeader.Visibility = isMelee ? Visibility.Collapsed : Visibility.Visible;
        PickerBuddyScroll.Visibility = isMelee ? Visibility.Collapsed : Visibility.Visible;
        PickerBuddyItems.ItemsSource = options.Buddies;

        PersonalizationGunOverride? existingOverride = null;
        preset?.Guns.TryGetValue(weaponId, out existingOverride);
        RemoveWeaponOverrideButton.Visibility = existingOverride is not null ? Visibility.Visible : Visibility.Collapsed;

        var initialSkin = (existingOverride is null
            ? null
            : options.Skins.FirstOrDefault(s =>
                string.Equals(s.SkinId, existingOverride.SkinId, StringComparison.OrdinalIgnoreCase) ||
                s.Chromas.Any(c => string.Equals(c.ChromaId, existingOverride.ChromaId, StringComparison.OrdinalIgnoreCase))))
            ?? options.Skins[0];

        SelectPickerSkin(initialSkin, existingOverride?.ChromaId);

        var initialBuddy = existingOverride switch
        {
            { CharmMode: CharmOverrideMode.Clear } =>
                options.Buddies.FirstOrDefault(b => b.Mode == CharmOverrideMode.Clear),
            { CharmMode: CharmOverrideMode.Set } =>
                options.Buddies.FirstOrDefault(b =>
                    b.Mode == CharmOverrideMode.Set &&
                    (string.Equals(b.CharmId, existingOverride.CharmId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(b.CharmLevelId, existingOverride.CharmLevelId, StringComparison.OrdinalIgnoreCase))),
            _ => options.Buddies.FirstOrDefault(b => b.Mode == CharmOverrideMode.KeepExisting)
        } ?? options.Buddies[0];

        SelectPickerBuddy(initialBuddy);
        WeaponPickerOverlay.Visibility = Visibility.Visible;
    }

    private void SelectPickerSkin(PickerSkinItem skin, string? preferredChromaId = null)
    {
        if (_activePickerOptions is null) return;
        _activePickerSkin = skin;
        foreach (var item in _activePickerOptions.Skins)
            item.IsSelected = ReferenceEquals(item, skin);

        PickerChromaItems.ItemsSource = skin.Chromas;
        var targetChroma = (preferredChromaId is null
            ? null
            : skin.Chromas.FirstOrDefault(c => string.Equals(c.ChromaId, preferredChromaId, StringComparison.OrdinalIgnoreCase)))
            ?? skin.Chromas[0];
        SelectPickerChroma(targetChroma);
    }

    private void SelectPickerChroma(PickerChromaItem chroma)
    {
        if (_activePickerSkin is null) return;
        _activePickerChroma = chroma;
        foreach (var item in _activePickerSkin.Chromas)
            item.IsSelected = ReferenceEquals(item, chroma);

        PickerPreviewName.Text = chroma.Name;
        PickerPreviewImage.Source = Uri.TryCreate(chroma.Image ?? _activePickerSkin.PreviewImage, UriKind.Absolute, out var imgUri)
            ? new BitmapImage(imgUri)
            : null;
    }

    private void SelectPickerBuddy(PickerBuddyItem buddy)
    {
        if (_activePickerOptions is null) return;
        _activePickerBuddy = buddy;
        foreach (var item in _activePickerOptions.Buddies)
            item.IsSelected = ReferenceEquals(item, buddy);
    }

    private void PickerSkinItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PickerSkinItem skin })
            SelectPickerSkin(skin);
    }

    private void PickerChromaItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PickerChromaItem chroma })
            SelectPickerChroma(chroma);
    }

    private void PickerBuddyItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PickerBuddyItem buddy })
            SelectPickerBuddy(buddy);
    }

    private void PickerSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_activePickerOptions is null) return;
        var query = PickerSearchBox.Text.Trim();
        PickerSearchHint.Visibility = string.IsNullOrEmpty(PickerSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        PickerSkinItems.ItemsSource = string.IsNullOrEmpty(query)
            ? _activePickerOptions.Skins
            : _activePickerOptions.Skins.Where(s => s.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
    }

    private async void RefreshOwnedCosmetics_Click(object sender, RoutedEventArgs e)
    {
        if (_activePickerOptions is null) return;
        await EnsureOwnedCosmeticsLoadedAsync(forceRefresh: true);
        await OpenWeaponPickerAsync(_activePickerOptions.WeaponId);
    }

    private async void SaveWeaponOverride_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLoadoutAgent is null || _activePickerOptions is null ||
            _activePickerSkin is null || _activePickerChroma is null)
            return;

        var buddyMode = _activePickerBuddy?.Mode ?? CharmOverrideMode.KeepExisting;
        var weaponOverride = new PersonalizationGunOverride(
            _activePickerOptions.WeaponId,
            _activePickerSkin.SkinId,
            _activePickerSkin.EffectiveLevelId,
            _activePickerChroma.ChromaId,
            buddyMode,
            buddyMode == CharmOverrideMode.Set ? _activePickerBuddy?.CharmInstanceId : null,
            buddyMode == CharmOverrideMode.Set ? _activePickerBuddy?.CharmId : null,
            buddyMode == CharmOverrideMode.Set ? _activePickerBuddy?.CharmLevelId : null);

        AgentLoadoutStore.SetWeaponOverride(_selectedLoadoutAgent.Id, weaponOverride);
        _selectedLoadoutAgent.HasLoadoutPreset = true;
        WeaponPickerOverlay.Visibility = Visibility.Collapsed;
        UpdateSelectedLoadoutAgentHeader();
        await RenderSelectedAgentPresetArsenalAsync(animate: false);
        SetAgentLoadoutFeedback(
            Loc.Format("Loadout_WeaponSavedOk", _selectedLoadoutAgent.Name, _activePickerSkin.Name),
            "#36B7C1");
    }

    private async void RemoveWeaponOverride_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLoadoutAgent is null || _activePickerOptions is null) return;
        AgentLoadoutStore.RemoveWeaponOverride(_selectedLoadoutAgent.Id, _activePickerOptions.WeaponId);
        _selectedLoadoutAgent.HasLoadoutPreset = AgentLoadoutStore.HasPreset(_selectedLoadoutAgent.Id);
        WeaponPickerOverlay.Visibility = Visibility.Collapsed;
        UpdateSelectedLoadoutAgentHeader();
        await RenderSelectedAgentPresetArsenalAsync(animate: false);
        RefreshAgentLoadoutStatusSummary();
    }

    private void CloseWeaponPicker_Click(object sender, RoutedEventArgs e) =>
        WeaponPickerOverlay.Visibility = Visibility.Collapsed;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        _discordPresenceEnabled = false;
        CancelChatRequests();
        _monitorCancellation?.Cancel();
        _presenceCancellation.Cancel();
        _updateCancellation.Cancel();
        _liveLoadoutsCancellation?.Cancel();
        _discordPresenceCancellation?.Cancel();
    }
}
