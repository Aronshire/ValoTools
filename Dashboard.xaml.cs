using System.Collections.ObjectModel;
using System.ComponentModel;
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

    public Dashboard()
    {
        InitializeComponent();
        AgentItems.ItemsSource = _visibleAgents;
        _discordPresence = new DiscordPresenceService(_riot, () => _allAgents);
        _discordPresence.StatusChanged += DiscordPresence_StatusChanged;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AnimateEntrance();
        VersionText.Text = $"v{UpdateService.CurrentVersion.ToString(3)}";
        if (UpdateService.IsInstalled()) _ = WatchForUpdatesAsync();
        _ = WatchValorantPresenceAsync(_presenceCancellation.Token);
        await LoadAgentsAsync();
        _discordPresenceEnabled = SettingsStore.LoadDiscordPresenceEnabled();
        UpdateDiscordPresenceButton();
        if (_discordPresenceEnabled) StartDiscordPresence();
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
            ? "Rich Presence'ı kapat" : "Rich Presence'ı aç";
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
            ? "Discord bağlantısı aranıyor" : "Rich Presence kapalı";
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
        UpdateText.Text = "Yeni sürüm denetleniyor...";
        UpdateButton.Content = "KONTROL EDİLİYOR...";
        UpdateButton.IsEnabled = false;
        try
        {
            _availableUpdate = await _updates.CheckAsync(_updateCancellation.Token);
            if (_availableUpdate is null)
            {
                UpdateText.Text = "En güncel sürümü kullanıyorsun.";
                UpdateButton.Content = "GÜNCELLEMEYİ KONTROL ET";
                UpdateButton.IsEnabled = true;
                return;
            }

            var version = _availableUpdate.Version.ToString(3);
            UpdateText.Text = $"v{version} indiriliyor • %0";
            UpdateButton.Content = "İNDİRİLİYOR...";
            var progress = new Progress<int>(percent =>
            {
                if (!_updateCancellation.IsCancellationRequested)
                    UpdateText.Text = $"v{version} indiriliyor • %{percent}";
            });
            _installerPath = await _updates.DownloadAsync(_availableUpdate, progress, _updateCancellation.Token);
            UpdateText.Text = $"v{version} indirildi. Kuruluma hazır.";
            UpdateButton.Content = "GÜNCELLEMEYİ KUR  ↗";
            UpdateButton.IsEnabled = true;
        }
        catch (OperationCanceledException) when (_updateCancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_updateCancellation.IsCancellationRequested) return;
            UpdateText.Text = "Güncelleme denetlenemedi. Tekrar deneyebilirsin.";
            UpdateButton.Content = "TEKRAR DENE  ↻";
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
                "Güncelleme kurulurken ajan izleme duracak. Devam edilsin mi?", "ValoTools güncellemesi",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            UpdateButton.IsEnabled = false;
            UpdateText.Text = "Kurulum dosyası doğrulanıyor...";
            var verifiedPath = await _updates.DownloadAsync(_availableUpdate, null, _updateCancellation.Token);
            UpdateService.StartInstaller(verifiedPath);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateText.Text = $"Kurulum başlatılamadı: {ex.Message}";
            UpdateButton.IsEnabled = true;
        }
    }

    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        var dark = 1;
        DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAgentsAsync();

    private async Task LoadAgentsAsync()
    {
        try
        {
            var previousOwnership = _allAgents.ToDictionary(agent => agent.Id, agent => agent.IsOwned,
                StringComparer.OrdinalIgnoreCase);
            _allAgents = await _catalog.GetAgentsAsync();
            foreach (var agent in _allAgents)
                if (previousOwnership.TryGetValue(agent.Id, out var isOwned)) agent.IsOwned = isOwned;
            _ownershipLoadedPlayerId = null;
            AgentCount.Text = $"{_allAgents.Count} AJAN";
            RefreshAgents();
            var saved = _selectedAgent?.Id ?? SettingsStore.LoadAgentId();
            SelectAgent(_allAgents.FirstOrDefault(a => a.Id == saved));
            if (_selectedAgent is { IsOwned: false })
                SelectAgent(_allAgents.FirstOrDefault(a => a.IsOwned));
            StartButton.IsEnabled = _selectedAgent is { IsOwned: true };
            DetailText.Text = "Ajanını seç ve izlemeyi başlat. Bölge otomatik algılanır.";
            SetStatus("HAZIR", "#36B7C1");
        }
        catch (Exception ex)
        {
            DetailText.Text = $"Ajan listesi yüklenemedi: {ex.Message}";
            SetStatus("BAĞLANTI HATASI", "#E46B75");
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
        AgentCount.Text = $"{_visibleAgents.Count} / {_allAgents.Count} AJAN";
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
        SelectedRole.Text = agent.Role.ToUpperInvariant();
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
            StartButton.Content = "İZLEMEYİ BAŞLAT  →";
            SetActivity(false);
            SetStatus("DURDURULDU", "#D9B979");
            DetailText.Text = "İzleme durduruldu.";
            return;
        }
        if (_selectedAgent is null) return;
        var cancellation = new CancellationTokenSource();
        _monitorCancellation = cancellation;
        AgentItems.IsEnabled = false;
        StartButton.Content = "İZLEMEYİ DURDUR  ■";
        SetActivity(true);
        SetStatus("İZLENİYOR", "#36B7C1");
        var monitor = new MatchMonitor(_riot, _selectedAgent, Report);
        try { await monitor.RunAsync(cancellation.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            if (_monitorCancellation == cancellation)
            {
                _monitorCancellation = null;
                AgentItems.IsEnabled = true;
                StartButton.Content = "İZLEMEYİ BAŞLAT  →";
                SetActivity(false);
                SetStatus("DURDURULDU", "#D9B979");
            }
            cancellation.Dispose();
        }
    }

    private void Report(MonitorUpdate update)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.Invoke(() =>
        {
            if (update.Message != _lastMessage)
            {
                DetailText.Text = update.Message;
                _lastMessage = update.Message;
            }
            RegionText.Text = update.Region is null
                ? update.IsError ? "BÖLGE  •  BAĞLANTI HATASI" : "BÖLGE  •  VALORANT BEKLENİYOR"
                : $"BÖLGE  •  {update.Region}";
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
                        _nextOwnershipCheckUtc = DateTime.MinValue;
                    }
                    if (presence is not null && _lastPresenceName is not null &&
                        !string.Equals(_lastPresenceName, displayName, StringComparison.OrdinalIgnoreCase))
                    {
                        _ownershipLoadedPlayerId = null;
                        _nextOwnershipCheckUtc = DateTime.MinValue;
                    }
                    if (presence is not null) _lastPresenceName = displayName;
                    ShowValorantPresence(presence);
                    if (presence is not null) _ = RefreshOwnedAgentsAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch
            {
                if (!cancellationToken.IsCancellationRequested)
                    ShowValorantPresence(null);
            }

            pollDelaySeconds = presenceDetected ? 8 : Math.Min(pollDelaySeconds * 2, 8);
            try { await Task.Delay(TimeSpan.FromSeconds(pollDelaySeconds), cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void ShowAgentsPage_Click(object sender, RoutedEventArgs e)
    {
        CancelChatRequests();
        _liveLoadoutsCancellation?.Cancel();
        _liveLoadoutsCancellation?.Dispose();
        _liveLoadoutsCancellation = null;
        AgentsPage.Visibility = Visibility.Visible;
        LoadoutsPage.Visibility = Visibility.Collapsed;
        MessagesPage.Visibility = Visibility.Collapsed;
        SetActiveNavigation(AgentNavButton);
    }

    private void ShowLoadoutsPage_Click(object sender, RoutedEventArgs e)
    {
        CancelChatRequests();
        AgentsPage.Visibility = Visibility.Collapsed;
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
        _liveLoadoutsCancellation?.Cancel();
        _liveLoadoutsCancellation?.Dispose();
        _liveLoadoutsCancellation = null;
        AgentsPage.Visibility = Visibility.Collapsed;
        LoadoutsPage.Visibility = Visibility.Collapsed;
        MessagesPage.Visibility = Visibility.Visible;
        SetActiveNavigation(MessagesNavButton);
        await LoadChatConversationsAsync();
    }

    private void SetActiveNavigation(Button activeButton)
    {
        foreach (var button in new[] { AgentNavButton, MatchLoadoutsNavButton, MessagesNavButton })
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
        ChatListEmptyText.Text = "Sohbetler yükleniyor...";
        ChatListEmptyText.Visibility = Visibility.Visible;
        ChatListStatusText.Text = "Yerel Riot sohbetleri okunuyor...";
        ChatPageStatusText.Text = "SOHBETLER YÜKLENİYOR";
        ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
        SelectedConversationText.Text = "Bir kişi seç";
        SelectedConversationDetailText.Text = "";
        ChatMessagesEmptyText.Text = "Mesajları görüntülemek için soldan bir konuşma seç.";
        ChatMessagesEmptyText.Visibility = Visibility.Visible;

        try
        {
            var overview = await _riot.GetChatConversationsAsync(cancellation.Token);
            if (!ReferenceEquals(_chatListCancellation, cancellation)) return;

            _currentChatPlayerId = overview.CurrentPlayerId;
            _chatConversations = overview.Conversations.ToList();
            ChatConversationItems.ItemsSource = _chatConversations;
            ChatListEmptyText.Text = _chatConversations.Count == 0 ? "Aktif sohbet bulunamadı." : "";
            ChatListEmptyText.Visibility = _chatConversations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ChatListStatusText.Text = _chatConversations.Count == 0
                ? "Riot Client'ta gösterilecek bir konuşma yok."
                : "Mesaj içeriği, bir konuşmayı seçtiğinde yüklenir.";
            ChatPageStatusText.Text = $"{_chatConversations.Count} GÖRÜŞME";
            ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#36B7C1"));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[CHAT] Conversation list failed: {ex.GetType().Name}.");
            ChatListEmptyText.Text = "Sohbetler yüklenemedi.";
            ChatListEmptyText.Visibility = Visibility.Visible;
            ChatListStatusText.Text = "Riot Client'ın açık olduğundan emin olup Yenile'ye bas.";
            ChatPageStatusText.Text = "SOHBETLER ALINAMADI";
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
        ChatMessagesEmptyText.Text = "Mesaj geçmişi yükleniyor...";
        ChatMessagesEmptyText.Visibility = Visibility.Visible;
        SelectedConversationText.Text = conversation.DisplayName;
        SelectedConversationDetailText.Text = conversation.Subtitle;
        ChatPageStatusText.Text = "MESAJLAR YÜKLENİYOR";
        ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));

        try
        {
            var messages = await _riot.GetChatHistoryAsync(
                conversation.Id, _currentChatPlayerId, cancellation.Token);
            if (!ReferenceEquals(_chatHistoryCancellation, cancellation)) return;

            ChatMessageItems.ItemsSource = messages;
            ChatMessagesEmptyText.Text = "Bu konuşmada gösterilecek mesaj yok.";
            ChatMessagesEmptyText.Visibility = messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ChatPageStatusText.Text = $"{messages.Count} MESAJ";
            ChatStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#36B7C1"));
            if (messages.Count > 0) ChatMessagesScroll.ScrollToEnd();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[CHAT] Message history failed: {ex.GetType().Name}.");
            ChatMessagesEmptyText.Text = "Mesajlar alınamadı. Konuşma listesini yenileyip tekrar dene.";
            ChatMessagesEmptyText.Visibility = Visibility.Visible;
            ChatPageStatusText.Text = "MESAJLAR ALINAMADI";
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
                    LoadoutStatusText.Text = "Önce maçınızın başlamasını bekleyin.";
                    LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
                    if (hadActiveMatch || !_defaultArsenalLoaded)
                        await DisplayArsenalAsync(null, animate: hadActiveMatch, cancellationToken);
                }
                else if (!string.Equals(matchId, _currentLiveMatchId, StringComparison.OrdinalIgnoreCase))
                {
                    LoadoutStatusText.Text = "Maç bulundu, oyuncu loadoutları yükleniyor...";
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
                                AgentName = agent?.Name ?? "Bilinmeyen ajan",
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
                        LoadoutStatusText.Text = $"Maç aktif • {_livePlayers.Count} oyuncu";
                        LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#36B7C1"));
                    }
                    else
                    {
                        LoadoutStatusText.Text = "Maç bulundu, loadout verisi hazırlanıyor...";
                        LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9B979"));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (HttpRequestException ex)
            {
                LoadoutStatusText.Text = $"Maç verisi alınamadı: HTTP {(int?)ex.StatusCode ?? 0}. Tekrar deneniyor.";
                LoadoutStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E46B75"));
            }
            catch (Exception ex)
            {
                LoadoutStatusText.Text = $"Maç verisi alınamadı: {ex.Message}";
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
                LoadoutStatusText.Text = "Silah kataloğu yüklenemedi; bağlantınızı kontrol edin.";
        }
    }

    private async Task RefreshOwnedAgentsAsync(CancellationToken cancellationToken)
    {
        if (_allAgents.Count == 0 || _ownershipCheckRunning || DateTime.UtcNow < _nextOwnershipCheckUtc) return;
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
            DetailText.Text = $"Sahip olunan ajanlar yüklendi: {ownedIds.Count} / {_allAgents.Count}.";
            SetStatus("AJANLAR YÜKLENDİ", "#36B7C1");
            RefreshAgents();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _nextOwnershipCheckUtc = DateTime.UtcNow.AddSeconds(30);
            var cause = ex switch
            {
                HttpRequestException { StatusCode: { } statusCode } =>
                    $"HTTP {(int)statusCode} {statusCode}",
                JsonException => "API yanıtı beklenen biçimde değil",
                _ => ex.Message
            };
            DetailText.Text = $"Ajan sahipliği okunamadı ({cause}). 30 sn sonra tekrar denenecek.";
        }
        finally { _ownershipCheckRunning = false; }
    }

    private void ShowValorantPresence(ValorantPresence? presence)
    {
        SidebarStatusText.Text = presence is null ? "OYUN BEKLENİYOR" : "VALORANT ALGILANDI";
        SidebarStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            presence is null ? "#A8ADB3" : "#83D8DE"));
        ConnectionDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            presence is null ? "#777A82" : "#36B7C1"));
        PlayerIdentityText.Text = presence?.DisplayName ??
            (presence is null ? "VALORANT oturumu aranıyor" : "Oyuncu adı yükleniyor");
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

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _discordPresenceEnabled = false;
        CancelChatRequests();
        _monitorCancellation?.Cancel();
        _presenceCancellation.Cancel();
        _updateCancellation.Cancel();
        _liveLoadoutsCancellation?.Cancel();
        _discordPresenceCancellation?.Cancel();
    }
}
