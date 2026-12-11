using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using PickMoney.App.Models;
using PickMoney.App.Services;

namespace PickMoney.App.ViewModels;

public class MainViewModel : ObservableObject
{
    private readonly ConfigService _configService;
    private readonly TradingOrchestrator _tradingOrchestrator;
    private readonly IBinanceFuturesService _binanceService;
    private readonly NotificationService _notificationService;
    private readonly NetValueHistoryService _netValueHistoryService;
    private readonly DispatcherTimer _scanTimer;
    private readonly DispatcherTimer _equityTimer;
    private readonly DispatcherTimer _tickerTimer;
    private readonly StringBuilder _logTextBuilder = new();
    private AppConfig _currentConfig = new();
    private string _triggerDropPercent = "3";
    private string _takeProfitMultiplier = "1.03";
    private string _scanIntervalSeconds = "60";
    private string _equityRefreshIntervalSeconds = "300";
    private string _tickerRefreshIntervalSeconds = "60";
    private string _feishuWebhooks = string.Empty;
    private string _manualSymbolsInput = string.Empty;
    private string _logText = string.Empty;
    private decimal _selectedAccountEquity;
    private decimal _selectedAccountWalletBalance;
    private decimal _selectedAccountAvailableBalance;
    private decimal _selectedAccountUnrealizedProfit;
    private decimal _selectedAccountPositionMarketValue;
    private int _selectedAccountPositionSymbolCount;
    private bool _isRunning;
    private bool _isImportingManualSymbols;
    private bool _equityRefreshing;
    private bool _tickerRefreshing;
    private AccountViewModel? _selectedAccount;
    private PositionViewModel? _selectedPosition;
    private CancellationTokenSource? _scanCancellation;

    public MainViewModel(ConfigService configService, TradingOrchestrator tradingOrchestrator, IBinanceFuturesService binanceService, NotificationService notificationService, NetValueHistoryService netValueHistoryService)
    {
        _configService = configService;
        _tradingOrchestrator = tradingOrchestrator;
        _binanceService = binanceService;
        _notificationService = notificationService;
        _netValueHistoryService = netValueHistoryService;
        Accounts = new ObservableCollection<AccountViewModel>();
        Positions = new ObservableCollection<PositionViewModel>();
        Logs = new ObservableCollection<LogEntryViewModel>();
        TopDropTickers = new ObservableCollection<TopDropItemViewModel>();
        RuntimeStates = new ObservableCollection<AccountRuntimeState>();

        AddAccountCommand = new RelayCommand(_ => AddAccount());
        RemoveAccountCommand = new RelayCommand(_ => RemoveSelectedAccount(), _ => SelectedAccount is not null);
        OpenAccountSettingsCommand = new RelayCommand(_ => OpenAccountSettings());
        OpenStrategySettingsCommand = new RelayCommand(_ => OpenStrategySettings());
        SaveConfigCommand = new RelayCommand(async _ => await RunSafeAsync(SaveConfigAsync, "保存配置"));
        StartCommand = new RelayCommand(async _ => await RunSafeAsync(StartAsync, "启动扫描"), _ => !IsRunning);
        StopCommand = new RelayCommand(_ => Stop(), _ => IsRunning);
        RefreshPositionsCommand = new RelayCommand(async _ => await RunSafeAsync(RefreshSelectedAccountPositionsAsync, "刷新持仓"), _ => SelectedAccount is not null);
        ImportManualSymbolsCommand = new RelayCommand(async _ => await RunSafeAsync(ImportManualSymbolsAsync, "手工导入"), _ => CanImportManualSymbols());
        ClosePositionCommand = new RelayCommand(async _ => await RunSafeAsync(CloseSelectedPositionAsync, "平仓"), _ => CanClosePosition());
        CloseAllPositionsCommand = new RelayCommand(async _ => await RunSafeAsync(CloseAllPositionsAsync, "一键平仓"), _ => CanCloseAllPositions());
        ShowNetValueCommand = new RelayCommand(async _ => await RunSafeAsync(ShowNetValueAsync, "打开净值"), _ => SelectedAccount is not null);

        _scanTimer = new DispatcherTimer();
        _scanTimer.Tick += async (_, _) => await ExecuteScanAsync();

        // 账户权益独立定时刷新：不依赖扫描是否启动，保证界面上的权益/净值始终是最新的
        _equityTimer = new DispatcherTimer();
        _equityTimer.Tick += async (_, _) => await RefreshAllAccountEquityAsync();

        // 跌幅榜独立定时刷新：不依赖扫描是否启动。
        // 之前只在扫描时刷新，未启动扫描时面板会一直停留在程序启动那一刻的快照，
        // 导致暴跌的币种（如 BULLA 跌 90%+）完全不出现在榜单里。
        _tickerTimer = new DispatcherTimer();
        _tickerTimer.Tick += async (_, _) => await RefreshTopDropTickersSafeAsync();
    }

    public ObservableCollection<AccountViewModel> Accounts { get; }
    public ObservableCollection<PositionViewModel> Positions { get; }
    public ObservableCollection<LogEntryViewModel> Logs { get; }
    public ObservableCollection<TopDropItemViewModel> TopDropTickers { get; }
    public ObservableCollection<AccountRuntimeState> RuntimeStates { get; }

    public RelayCommand AddAccountCommand { get; }
    public RelayCommand RemoveAccountCommand { get; }
    public RelayCommand OpenAccountSettingsCommand { get; }
    public RelayCommand OpenStrategySettingsCommand { get; }
    public RelayCommand SaveConfigCommand { get; }
    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand RefreshPositionsCommand { get; }
    public RelayCommand ImportManualSymbolsCommand { get; }
    public RelayCommand ClosePositionCommand { get; }
    public RelayCommand CloseAllPositionsCommand { get; }
    public RelayCommand ShowNetValueCommand { get; }

    public string TriggerDropPercent
    {
        get => _triggerDropPercent;
        set
        {
            if (SetProperty(ref _triggerDropPercent, value))
            {
                OnPropertyChanged(nameof(StrategySummary));
            }
        }
    }

    public string TakeProfitMultiplier
    {
        get => _takeProfitMultiplier;
        set
        {
            if (SetProperty(ref _takeProfitMultiplier, value))
            {
                OnPropertyChanged(nameof(StrategySummary));
            }
        }
    }

    public string ScanIntervalSeconds
    {
        get => _scanIntervalSeconds;
        set
        {
            if (SetProperty(ref _scanIntervalSeconds, value))
            {
                OnPropertyChanged(nameof(StrategySummary));
            }
        }
    }

    /// <summary>账户权益刷新间隔（秒）</summary>
    public string EquityRefreshIntervalSeconds
    {
        get => _equityRefreshIntervalSeconds;
        set
        {
            if (SetProperty(ref _equityRefreshIntervalSeconds, value))
            {
                OnPropertyChanged(nameof(StrategySummary));
                ApplyEquityTimerInterval();
            }
        }
    }

    /// <summary>跌幅榜刷新间隔（秒）</summary>
    public string TickerRefreshIntervalSeconds
    {
        get => _tickerRefreshIntervalSeconds;
        set
        {
            if (SetProperty(ref _tickerRefreshIntervalSeconds, value))
            {
                OnPropertyChanged(nameof(StrategySummary));
                ApplyTickerTimerInterval();
            }
        }
    }

    public string FeishuWebhooks
    {
        get => _feishuWebhooks;
        set
        {
            if (SetProperty(ref _feishuWebhooks, value))
            {
                OnPropertyChanged(nameof(WebhookSummary));
            }
        }
    }

    public string ManualSymbolsInput
    {
        get => _manualSymbolsInput;
        set
        {
            if (SetProperty(ref _manualSymbolsInput, value))
            {
                ImportManualSymbolsCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ManualSymbolsSummary));
            }
        }
    }

    public string StrategySummary => $"触发跌幅 {TriggerDropPercent}% · 目标涨幅倍数 {TakeProfitMultiplier} 倍 · 扫描间隔 {ScanIntervalSeconds} 秒 · 权益刷新 {EquityRefreshIntervalSeconds} 秒 · 榜单刷新 {TickerRefreshIntervalSeconds} 秒";

    public string WebhookSummary
    {
        get
        {
            var count = FeishuWebhooks
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Count(item => !string.IsNullOrWhiteSpace(item));
            return count == 0 ? "未配置飞书 Webhook" : $"已配置 {count} 个飞书 Webhook";
        }
    }

    public string ManualSymbolsSummary
    {
        get
        {
            var count = ParseManualSymbolsInput().Count;
            return count == 0 ? "未填写手工导入品种" : $"当前待导入 {count} 个品种";
        }
    }

    public string LogText
    {
        get => _logText;
        set => SetProperty(ref _logText, value);
    }

    public decimal SelectedAccountEquity
    {
        get => _selectedAccountEquity;
        set => SetProperty(ref _selectedAccountEquity, value);
    }

    public decimal SelectedAccountWalletBalance
    {
        get => _selectedAccountWalletBalance;
        set => SetProperty(ref _selectedAccountWalletBalance, value);
    }

    public decimal SelectedAccountAvailableBalance
    {
        get => _selectedAccountAvailableBalance;
        set => SetProperty(ref _selectedAccountAvailableBalance, value);
    }

    public decimal SelectedAccountUnrealizedProfit
    {
        get => _selectedAccountUnrealizedProfit;
        set => SetProperty(ref _selectedAccountUnrealizedProfit, value);
    }

    public decimal SelectedAccountPositionMarketValue
    {
        get => _selectedAccountPositionMarketValue;
        set => SetProperty(ref _selectedAccountPositionMarketValue, value);
    }

    public int SelectedAccountPositionSymbolCount
    {
        get => _selectedAccountPositionSymbolCount;
        set => SetProperty(ref _selectedAccountPositionSymbolCount, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (SetProperty(ref _isRunning, value))
            {
                StartCommand.RaiseCanExecuteChanged();
                StopCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsImportingManualSymbols
    {
        get => _isImportingManualSymbols;
        set
        {
            if (SetProperty(ref _isImportingManualSymbols, value))
            {
                ImportManualSymbolsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public AccountViewModel? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (SetProperty(ref _selectedAccount, value))
            {
                RemoveAccountCommand.RaiseCanExecuteChanged();
                RefreshPositionsCommand.RaiseCanExecuteChanged();
                CloseAllPositionsCommand.RaiseCanExecuteChanged();
                _ = RefreshSelectedAccountPositionsAsync();
            }
        }
    }

    public PositionViewModel? SelectedPosition
    {
        get => _selectedPosition;
        set
        {
            if (SetProperty(ref _selectedPosition, value))
            {
                ClosePositionCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public async Task InitializeAsync()
    {
        var config = await _configService.LoadAsync();
        _currentConfig = config;
        LoadConfig(config);
        AppendExternalLog("INFO", "SYSTEM", "配置加载完成。当前使用币安实盘服务。", DateTime.Now);
        await RefreshTopDropTickersAsync();

        // 启动权益定时刷新（不依赖扫描）
        ApplyEquityTimerInterval();
        await RefreshAllAccountEquityAsync();

        // 启动跌幅榜定时刷新（不依赖扫描）
        ApplyTickerTimerInterval();
    }

    public void AppendExternalLog(string level, string accountName, string message, DateTime? timestamp = null)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            // 无 Application 实例时（如单元测试）直接在当前线程执行
            AddLogEntry(level, accountName, message, timestamp);
            return;
        }

        dispatcher.Invoke(() => AddLogEntry(level, accountName, message, timestamp));
    }

    private void AddLogEntry(string level, string accountName, string message, DateTime? timestamp)
    {
        var logItem = new LogEntryViewModel
        {
            Timestamp = timestamp ?? DateTime.Now,
            Level = level,
            AccountName = accountName,
            Message = message
        };

        Logs.Insert(0, logItem);
        _logTextBuilder.Insert(0, FormatLogLine(logItem) + Environment.NewLine);
        LogText = _logTextBuilder.ToString();

        while (Logs.Count > 300)
        {
            Logs.RemoveAt(Logs.Count - 1);
        }

        TrimLogText();
    }

    public async Task RefreshSelectedAccountPositionsAsync()
    {
        if (SelectedAccount is null)
        {
            Positions.Clear();
            SelectedAccountEquity = 0m;
            SelectedAccountWalletBalance = 0m;
            SelectedAccountAvailableBalance = 0m;
            SelectedAccountUnrealizedProfit = 0m;
            SelectedAccountPositionMarketValue = 0m;
            SelectedAccountPositionSymbolCount = 0;
            return;
        }

        var accountModel = SelectedAccount.ToModel();
        var positions = await _binanceService.GetPositionsAsync(accountModel);
        var summary = await _binanceService.GetAccountAssetSummaryAsync(accountModel);

        Positions.Clear();
        foreach (var position in positions.Select(PositionViewModel.FromModel))
        {
            Positions.Add(position);
        }

        SelectedAccountEquity = summary.AccountEquity;
        SelectedAccountWalletBalance = summary.WalletBalance;
        SelectedAccountAvailableBalance = summary.AvailableBalance;
        SelectedAccountUnrealizedProfit = summary.UnrealizedProfit;
        SelectedAccountPositionMarketValue = summary.PositionMarketValue;
        SelectedAccountPositionSymbolCount = summary.PositionSymbolCount;
        SelectedAccount.UpdateEquity(summary.AccountEquity);
    }

    private bool CanClosePosition()
    {
        return SelectedAccount is not null
            && SelectedPosition is not null
            && !string.IsNullOrWhiteSpace(SelectedPosition.Symbol);
    }

    private async Task CloseSelectedPositionAsync()
    {
        if (SelectedAccount is null || SelectedPosition is null)
        {
            return;
        }

        var accountModel = SelectedAccount.ToModel();
        var symbol = SelectedPosition.Symbol;

        try
        {
            AppendExternalLog("INFO", SelectedAccount.AccountName, $"正在平仓 {symbol}...", DateTime.Now);
            await _binanceService.ClosePositionAsync(accountModel, symbol, CancellationToken.None);
            AppendExternalLog("TRADE", SelectedAccount.AccountName, $"已手动平仓 {symbol}。", DateTime.Now);
            await RefreshSelectedAccountPositionsAsync();
        }
        catch (Exception ex)
        {
            AppendExternalLog("ERROR", SelectedAccount.AccountName, $"平仓 {symbol} 失败：{ex.Message}", DateTime.Now);
        }
    }

    private bool CanCloseAllPositions()
    {
        return SelectedAccount is not null && Positions.Count > 0;
    }

    private async Task CloseAllPositionsAsync()
    {
        if (SelectedAccount is null || Positions.Count == 0)
        {
            return;
        }

        var accountModel = SelectedAccount.ToModel();
        var symbols = Positions.Select(p => p.Symbol).ToList();
        AppendExternalLog("INFO", SelectedAccount.AccountName, $"正在一键清仓，共 {symbols.Count} 个合约...", DateTime.Now);

        foreach (var symbol in symbols)
        {
            try
            {
                await _binanceService.ClosePositionAsync(accountModel, symbol, CancellationToken.None);
                AppendExternalLog("TRADE", SelectedAccount.AccountName, $"  已平仓 {symbol}。", DateTime.Now);
            }
            catch (Exception ex)
            {
                AppendExternalLog("ERROR", SelectedAccount.AccountName, $"清仓 {symbol} 失败：{ex.Message}", DateTime.Now);
            }
        }

        AppendExternalLog("TRADE", SelectedAccount.AccountName, $"一键清仓完成，共平掉 {symbols.Count} 个合约。", DateTime.Now);
        await RefreshSelectedAccountPositionsAsync();
    }

    private async Task StartAsync()
    {
        await SaveConfigAsync();
        IsRunning = true;
        _scanCancellation = new CancellationTokenSource();
        ImportManualSymbolsCommand.RaiseCanExecuteChanged();
        _scanTimer.Interval = TimeSpan.FromSeconds(GetScanInterval());
        _scanTimer.Start();
        AppendExternalLog("INFO", "SYSTEM", $"扫描已启动，间隔 {_scanTimer.Interval.TotalSeconds} 秒。", DateTime.Now);
        await ExecuteScanAsync();
    }

    private void Stop()
    {
        _scanTimer.Stop();
        _scanCancellation?.Cancel();
        _scanCancellation = null;
        IsRunning = false;
        ImportManualSymbolsCommand.RaiseCanExecuteChanged();
        AppendExternalLog("INFO", "SYSTEM", "扫描已停止。", DateTime.Now);
    }

    private async Task ExecuteScanAsync()
    {
        if (!IsRunning)
        {
            return;
        }

        try
        {
            _currentConfig = BuildConfig();
            _scanTimer.Interval = TimeSpan.FromSeconds(GetScanInterval());
            await RefreshTopDropTickersAsync();
            await _tradingOrchestrator.ScanAsync(_currentConfig, RuntimeStates, RefreshPositionByAccountIdAsync, UpdateAccountEquity, _scanCancellation?.Token ?? CancellationToken.None);
            await PushDailyAccountSummaryIfNeededAsync(_scanCancellation?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppendExternalLog("ERROR", "SYSTEM", $"扫描异常：{ex.Message}", DateTime.Now);
        }
    }

    private async Task RefreshTopDropTickersAsync()
    {
        var tickers = await _binanceService.GetTickersAsync(_scanCancellation?.Token ?? CancellationToken.None);
        var triggerThreshold = ParseDecimal(TriggerDropPercent, 3m);
        var topDrops = tickers
            .OrderByDescending(item => item.DropPercent)
            .Take(10)
            .Select(item => new TopDropItemViewModel
            {
                Symbol = item.Symbol,
                DropPercent = item.DropPercent,
                ThresholdGap = decimal.Round(item.DropPercent - triggerThreshold, 2, MidpointRounding.AwayFromZero),
                LastPrice = item.LastPrice,
                OpenPrice = item.OpenPrice
            })
            .ToList();

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            ApplyTopDropTickers(topDrops);
        }
        else
        {
            dispatcher.Invoke(() => ApplyTopDropTickers(topDrops));
        }

        if (topDrops.Count > 0)
        {
            var summary = string.Join("，", topDrops.Select(item => $"{item.Symbol} {item.DropPercent:F2}%"));
            AppendExternalLog("MARKET", "SYSTEM", $"本轮跌幅前{topDrops.Count}：{summary}", DateTime.Now);
        }
    }

    private void ApplyTopDropTickers(List<TopDropItemViewModel> topDrops)
    {
        TopDropTickers.Clear();
        foreach (var item in topDrops)
        {
            TopDropTickers.Add(item);
        }
    }

    /// <summary>
    /// 跌幅榜定时刷新（独立于扫描）。
    /// 异常时只记录日志，不打断主流程。
    /// </summary>
    private async Task RefreshTopDropTickersSafeAsync()
    {
        if (_tickerRefreshing)
        {
            // 上一轮还没跑完，避免重入堆积
            return;
        }

        _tickerRefreshing = true;
        try
        {
            await RefreshTopDropTickersAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppendExternalLog("WARN", "SYSTEM", $"刷新跌幅榜失败：{ex.Message}", DateTime.Now);
        }
        finally
        {
            _tickerRefreshing = false;
        }
    }

    private async Task RefreshPositionByAccountIdAsync(Guid accountId)
    {
        if (SelectedAccount is null || SelectedAccount.Id != accountId)
        {
            return;
        }

        await RefreshSelectedAccountPositionsAsync();
    }

    private void UpdateAccountEquity(Guid accountId, decimal equity)
    {
        var account = Accounts.FirstOrDefault(item => item.Id == accountId);
        if (account is null)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            account.UpdateEquity(equity);
        }
        else
        {
            dispatcher.Invoke(() => account.UpdateEquity(equity));
        }

        // 记录当日净值/权益快照。每天只记录 3 次（每 8 小时一个时段：0-8/8-16/16-24），
        // 同一时段内重复只覆盖不新增，避免频繁写盘。
        _ = RecordNetValueAsync(account, equity);

        // 补记中间遗漏的日期（应用没开的那些天）
        _ = BackfillMissingNetValueDaysAsync(account, equity);
    }

    /// <summary>
    /// 定时刷新所有账户的权益与净值。
    /// 独立于交易扫描：即使没启动扫描，界面上的权益也会定时更新。
    /// </summary>
    private async Task RefreshAllAccountEquityAsync()
    {
        if (_equityRefreshing)
        {
            // 上一轮还没跑完，避免重入堆积
            return;
        }

        _equityRefreshing = true;
        try
        {
            foreach (var account in Accounts.ToList())
            {
                try
                {
                    var equity = await _binanceService.GetAccountEquityAsync(account.ToModel());
                    UpdateAccountEquity(account.Id, equity);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppendExternalLog("WARN", account.AccountName, $"定时刷新权益失败：{ex.Message}", DateTime.Now);
                }
            }
        }
        finally
        {
            _equityRefreshing = false;
        }
    }

    /// <summary>手动刷新单个账户的权益</summary>
    private async Task RefreshAccountEquityAsync(AccountViewModel account)
    {
        try
        {
            var equity = await _binanceService.GetAccountEquityAsync(account.ToModel());
            UpdateAccountEquity(account.Id, equity);
            AppendExternalLog("INFO", account.AccountName, $"权益已刷新：{equity:F2} USDT", DateTime.Now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppendExternalLog("WARN", account.AccountName, $"刷新权益失败：{ex.Message}", DateTime.Now);
        }
    }

    /// <summary>应用权益刷新间隔并启动定时器</summary>
    private void ApplyEquityTimerInterval()
    {
        var seconds = Math.Max(30, (int)ParseDecimal(EquityRefreshIntervalSeconds, 300m));
        _equityTimer.Interval = TimeSpan.FromSeconds(seconds);

        if (!_equityTimer.IsEnabled)
        {
            _equityTimer.Start();
        }
    }

    /// <summary>应用跌幅榜刷新间隔并启动定时器</summary>
    private void ApplyTickerTimerInterval()
    {
        var seconds = Math.Max(15, (int)ParseDecimal(TickerRefreshIntervalSeconds, 60m));
        _tickerTimer.Interval = TimeSpan.FromSeconds(seconds);

        if (!_tickerTimer.IsEnabled)
        {
            _tickerTimer.Start();
        }
    }

    private async Task RecordNetValueAsync(AccountViewModel account, decimal equity)
    {
        try
        {
            await _netValueHistoryService.RecordAsync(
                account.Id,
                account.AccountName,
                account.InitialCapital,
                equity);
        }
        catch (Exception ex)
        {
            AppendExternalLog("WARN", "SYSTEM", $"记录净值快照失败：{ex.Message}", DateTime.Now);
        }
    }

    /// <summary>
    /// 补记缺口日期的净值快照。
    /// 当天收盘后的快照以收盘权益为准；更早的缺口日只能沿用最近一次已知权益，
    /// 避免历史曲线出现空白。
    /// </summary>
    private async Task BackfillMissingNetValueDaysAsync(AccountViewModel account, decimal equity)
    {
        try
        {
            var history = await _netValueHistoryService.LoadAsync(account.Id);
            if (account.InitialCapital <= 0)
            {
                return;
            }

            var today = DateOnly.FromDateTime(DateTime.Now);
            var lastDate = history.Records.Count > 0 ? history.Records.Max(item => item.Date) : (DateOnly?)null;

            // 最后一条记录距今超过一天，说明中间有没记录的日期
            if (lastDate is null || lastDate.Value >= today)
            {
                return;
            }

            var netValue = equity / account.InitialCapital;
            var gap = lastDate.Value.AddDays(1);

            while (gap < today)
            {
                await _netValueHistoryService.RecordAsync(
                    account.Id,
                    account.AccountName,
                    account.InitialCapital,
                    equity,
                    gap);
                gap = gap.AddDays(1);
            }

            AppendExternalLog(
                "INFO",
                account.AccountName,
                $"已补记 {(today.DayNumber - lastDate.Value.DayNumber) - 1} 个遗漏日期的净值快照（沿用最近权益 {equity:F2}）。",
                DateTime.Now);
        }
        catch (Exception ex)
        {
            AppendExternalLog("WARN", "SYSTEM", $"补记净值快照失败：{ex.Message}", DateTime.Now);
        }
    }

    private async Task ShowNetValueAsync()
    {
        var account = SelectedAccount;
        if (account is null)
        {
            return;
        }

        await ShowNetValueForAccountAsync(account);
    }

    private async Task ShowNetValueForAccountAsync(AccountViewModel account)
    {
        // 点开弹窗时立即拉一次最新权益，保证今天的快照是最新的。
        // 这里不能只依赖扫描时的缓存：若某个账户在扫描中被跳过或权益读取失败，
        // 点击弹窗就是补齐当天数据的唯一机会。
        if (!account.HasEquity)
        {
            try
            {
                var equity = await _binanceService.GetAccountEquityAsync(account.ToModel());
                account.UpdateEquity(equity);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppendExternalLog("WARN", account.AccountName, $"刷新账户权益失败：{ex.Message}", DateTime.Now);
            }
        }

        // 这里不再写净值快照：
        // 每天固定 3 次（每 8 小时）由定时刷新记录，点开弹窗只读不写，
        // 否则用户随便点几次就把「每天 3 次」的记录节奏打乱了。
        // 上面仅在缺失权益时才拉一次，用于展示，不落盘。

        var viewModel = new NetValueWindowViewModel(
            _netValueHistoryService,
            account.Id,
            account.AccountName,
            account.InitialCapital);

        await viewModel.LoadAsync();

        var window = new NetValueWindow { DataContext = viewModel };
        window.ShowDialog();
    }

    private async void OpenAccountSettings()
    {
        try
        {
            var dialogViewModel = new AccountSettingsViewModel(Accounts.Select(account => account.ToModel()));
            var window = new AccountSettingsWindow(dialogViewModel);
            var result = window.ShowDialog();
            if (result != true)
            {
                return;
            }

            var selectedAccountId = SelectedAccount?.Id;
            ApplyAccounts(dialogViewModel.BuildAccounts(), selectedAccountId);
            await SaveConfigAsync();
            AppendExternalLog("INFO", "SYSTEM", "账户配置已更新。", DateTime.Now);

            if (IsRunning)
            {
                AppendExternalLog("INFO", "SYSTEM", "后续扫描将自动使用最新账户配置。", DateTime.Now);
            }
        }
        catch (Exception ex)
        {
            // async void 里未捕获的异常会直接杀死进程（表现为闪崩且无日志）
            AppendExternalLog("ERROR", "SYSTEM", $"打开账户设置失败：{ex.Message}", DateTime.Now);
        }
    }

    private async void OpenStrategySettings()
    {
        try
        {
            var dialogViewModel = new StrategySettingsViewModel(
                TriggerDropPercent,
                TakeProfitMultiplier,
                ScanIntervalSeconds,
                FeishuWebhooks,
                ManualSymbolsInput,
                EquityRefreshIntervalSeconds,
                TickerRefreshIntervalSeconds);
            var window = new StrategySettingsWindow(dialogViewModel);
            var result = window.ShowDialog();
            if (result != true)
            {
                return;
            }

            TriggerDropPercent = dialogViewModel.TriggerDropPercent;
            TakeProfitMultiplier = dialogViewModel.TakeProfitMultiplier;
            ScanIntervalSeconds = dialogViewModel.ScanIntervalSeconds;
            FeishuWebhooks = dialogViewModel.FeishuWebhooks;
            ManualSymbolsInput = dialogViewModel.ManualSymbolsInput;
            EquityRefreshIntervalSeconds = dialogViewModel.EquityRefreshIntervalSeconds;
            TickerRefreshIntervalSeconds = dialogViewModel.TickerRefreshIntervalSeconds;

            await SaveConfigAsync();
            AppendExternalLog("INFO", "SYSTEM", "策略配置已更新。", DateTime.Now);

            if (IsRunning)
            {
                _scanTimer.Interval = TimeSpan.FromSeconds(GetScanInterval());
                AppendExternalLog("INFO", "SYSTEM", $"扫描间隔已更新为 {_scanTimer.Interval.TotalSeconds} 秒。", DateTime.Now);
            }

            AppendExternalLog("INFO", "SYSTEM", $"权益刷新间隔已更新为 {_equityTimer.Interval.TotalSeconds} 秒。", DateTime.Now);
        }
        catch (Exception ex)
        {
            AppendExternalLog("ERROR", "SYSTEM", $"打开策略设置失败：{ex.Message}", DateTime.Now);
        }
    }

    /// <summary>
    /// 执行异步操作并兜住所有异常。
    /// RelayCommand 接收的是 async void lambda，未捕获异常会直接终止进程，
    /// 所以所有命令入口都必须经过这里。
    /// </summary>
    private async Task RunSafeAsync(Func<Task> action, string operation)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            // 正常取消，不记录
        }
        catch (Exception ex)
        {
            AppendExternalLog("ERROR", "SYSTEM", $"{operation}失败：{ex.Message}", DateTime.Now);
        }
    }

    private void AddAccount()
    {        var account = new AccountViewModel
        {
            AccountName = $"Account {Accounts.Count + 1}",
            ApiKey = string.Empty,
            SecretKey = string.Empty,
            AllocationParts = 5,
            BuyAmount = 100m,
            EnableOpenPosition = true,
            EnableTakeProfit = true
        };
        Accounts.Add(account);
        SelectedAccount = account;
    }

    private void RemoveSelectedAccount()
    {
        if (SelectedAccount is null)
        {
            return;
        }

        var current = SelectedAccount;
        Accounts.Remove(current);
        SelectedAccount = Accounts.FirstOrDefault();
    }

    private void LoadConfig(AppConfig config)
    {
        ApplyAccounts(config.Accounts);
        TriggerDropPercent = config.Strategy.TriggerDropPercent.ToString("0.##", CultureInfo.InvariantCulture);
        TakeProfitMultiplier = config.Strategy.TakeProfitMultiplier.ToString("0.####", CultureInfo.InvariantCulture);
        ScanIntervalSeconds = config.Strategy.ScanIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        EquityRefreshIntervalSeconds = config.Strategy.EquityRefreshIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        TickerRefreshIntervalSeconds = config.Strategy.TickerRefreshIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        FeishuWebhooks = string.Join(Environment.NewLine, config.Notification.FeishuWebhooks);
    }

    private async Task SaveConfigAsync()
    {
        var config = BuildConfig();
        _currentConfig = config;
        await _configService.SaveAsync(config);
        AppendExternalLog("INFO", "SYSTEM", "配置已保存。", DateTime.Now);
        OnPropertyChanged(nameof(StrategySummary));
        OnPropertyChanged(nameof(WebhookSummary));
        OnPropertyChanged(nameof(ManualSymbolsSummary));
    }

    private bool CanImportManualSymbols()
    {
        return !IsImportingManualSymbols
            && Accounts.Count > 0
            && !string.IsNullOrWhiteSpace(ManualSymbolsInput);
    }

    private async Task PushDailyAccountSummaryIfNeededAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.Now;
        if (now.Hour < 16)
        {
            return;
        }

        var state = _currentConfig.Notification.State ??= new NotificationState();
        var today = DateOnly.FromDateTime(now);
        if (state.LastDailySummaryDate == today)
        {
            return;
        }

        var summaries = new List<string>();
        foreach (var account in _currentConfig.Accounts)
        {
            // 单个账户失败不影响其他账户的统计
            try
            {
                var summary = await _binanceService.GetAccountAssetSummaryAsync(account, cancellationToken);
                summaries.Add($"{account.AccountName} - 账户权益 {summary.AccountEquity:F2} USDT | 钱包余额 {summary.WalletBalance:F2} USDT | 未实现盈亏 {summary.UnrealizedProfit:F2} USDT | 可用余额 {summary.AvailableBalance:F2} USDT");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppendExternalLog("WARN", account.AccountName, $"读取账户权益汇总失败，已跳过：{ex.Message}", now);
            }
        }

        if (summaries.Count == 0)
        {
            return;
        }

        var message = string.Join("\n", new[]
        {
            "【16:00 账户权益】",
            $"时间：{now:yyyy-MM-dd HH:mm:ss}",
            $"账户总数：{summaries.Count}",
            "明细：",
            string.Join("\n", summaries.Select(item => $"- {item}"))
        });
        await _notificationService.PushAsync(_currentConfig.Notification, message, cancellationToken);
        state.LastDailySummaryDate = today;
        await _configService.SaveAsync(_currentConfig);
        AppendExternalLog("INFO", "SYSTEM", "已推送当日 16:00 账户权益列表。", now);
    }

    private async Task ImportManualSymbolsAsync()
    {
        var symbols = ParseManualSymbolsInput();
        if (symbols.Count == 0)
        {
            AppendExternalLog("WARN", "SYSTEM", "请先输入要导入的合约代码，多个合约请用逗号分隔。", DateTime.Now);
            return;
        }

        IsImportingManualSymbols = true;
        try
        {
            await SaveConfigAsync();
            var config = BuildConfig();
            AppendExternalLog("INFO", "SYSTEM", $"开始手工导入品种：{string.Join(", ", symbols)}。", DateTime.Now);

            foreach (var account in config.Accounts)
            {
                IReadOnlyList<PositionInfo> positions;
                try
                {
                    positions = await _binanceService.GetPositionsAsync(account, _scanCancellation?.Token ?? CancellationToken.None);
                }
                catch (Exception ex)
                {
                    AppendExternalLog("ERROR", account.AccountName, $"查询持仓失败：{ex.Message}", DateTime.Now);
                    continue;
                }

                var unitAmount = account.AllocationParts <= 0
                    ? account.BuyAmount
                    : decimal.Round(account.BuyAmount / account.AllocationParts, 2, MidpointRounding.AwayFromZero);

                foreach (var symbol in symbols)
                {
                    if (positions.Any(position => position.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)))
                    {
                        AppendExternalLog("INFO", account.AccountName, $"已持有 {symbol}，跳过手工导入。", DateTime.Now);
                        continue;
                    }

                    try
                    {
                        await _binanceService.OpenLongPositionAsync(account, symbol, unitAmount, _scanCancellation?.Token ?? CancellationToken.None);
                        AppendExternalLog("TRADE", account.AccountName, $"手工导入买入 {symbol}，分摊后的单币金额 {unitAmount:F2} USDT。", DateTime.Now);
                    }
                    catch (PositionLimitExceededException ex)
                    {
                        AppendExternalLog("WARN", account.AccountName, $"手工导入 {symbol} 跳过：{ex.Message}", DateTime.Now);
                    }
                    catch (Exception ex)
                    {
                        AppendExternalLog("ERROR", account.AccountName, $"手工导入 {symbol} 失败：{ex.Message}", DateTime.Now);
                    }
                }

                if (SelectedAccount?.Id == account.Id)
                {
                    await RefreshSelectedAccountPositionsAsync();
                }
            }

            AppendExternalLog("INFO", "SYSTEM", "手工导入执行完成。", DateTime.Now);
        }
        finally
        {
            IsImportingManualSymbols = false;
        }
    }

    private List<string> ParseManualSymbolsInput()
    {
        return ManualSymbolsInput
            .Split(new[] { ',', '，', '\r', '\n', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim().ToUpperInvariant())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private AppConfig BuildConfig()
    {
        return new AppConfig
        {
            Accounts = Accounts.Select(account => account.ToModel()).ToList(),
            Strategy = new StrategyConfig
            {
                TriggerDropPercent = ParseDecimal(TriggerDropPercent, 3m),
                TakeProfitMultiplier = ParseDecimal(TakeProfitMultiplier, 1.03m),
                ScanIntervalSeconds = (int)ParseDecimal(ScanIntervalSeconds, 60m),
                EquityRefreshIntervalSeconds = (int)ParseDecimal(EquityRefreshIntervalSeconds, 300m),
                TickerRefreshIntervalSeconds = (int)ParseDecimal(TickerRefreshIntervalSeconds, 60m)
            },
            Notification = new NotificationConfig
            {
                FeishuWebhooks = FeishuWebhooks
                    .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(item => item.Trim())
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .ToList(),
                State = _currentConfig.Notification.State
            }
        };
    }

    private void ApplyAccounts(IEnumerable<AccountConfig> accounts, Guid? preferredSelectedAccountId = null)
    {
        var previousSelectedId = preferredSelectedAccountId ?? SelectedAccount?.Id;
        var accountViewModels = accounts.Select(AccountViewModel.FromModel).ToList();

        Accounts.Clear();
        foreach (var account in accountViewModels)
        {
            account.ShowNetValueCommand = new RelayCommand(async _ => await RunSafeAsync(() => ShowNetValueForAccountAsync(account), "打开净值"));
            account.RefreshEquityCommand = new RelayCommand(async _ => await RunSafeAsync(() => RefreshAccountEquityAsync(account), "刷新权益"));
            Accounts.Add(account);
        }

        RuntimeStates.Clear();
        foreach (var account in accountViewModels)
        {
            RuntimeStates.Add(new AccountRuntimeState { AccountId = account.Id });
        }

        SelectedAccount = accountViewModels.FirstOrDefault(account => account.Id == previousSelectedId)
            ?? accountViewModels.FirstOrDefault();

        ImportManualSymbolsCommand.RaiseCanExecuteChanged();
    }

    private decimal ParseDecimal(string? input, decimal fallback)
    {
        return decimal.TryParse(input, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            || decimal.TryParse(input, NumberStyles.Any, CultureInfo.CurrentCulture, out value)
            ? value
            : fallback;
    }

    private int GetScanInterval()
    {
        var interval = (int)ParseDecimal(ScanIntervalSeconds, 60m);
        return interval <= 0 ? 60 : interval;
    }

    private static string FormatLogLine(LogEntryViewModel logItem)
    {
        return $"[{logItem.Timestamp:yyyy-MM-dd HH:mm:ss}] [{logItem.Level}] [{logItem.AccountName}] {logItem.Message}";
    }

    private void TrimLogText()
    {
        var lines = _logTextBuilder
            .ToString()
            .Split(new[] { Environment.NewLine }, StringSplitOptions.None)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Take(300)
            .ToList();

        _logTextBuilder.Clear();
        if (lines.Count > 0)
        {
            _logTextBuilder.Append(string.Join(Environment.NewLine, lines));
            _logTextBuilder.Append(Environment.NewLine);
        }

        LogText = _logTextBuilder.ToString();
    }
}
