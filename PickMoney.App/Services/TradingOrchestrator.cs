using System.Collections.ObjectModel;
using System.Windows;
using PickMoney.App.Models;

namespace PickMoney.App.Services;

public class TradingOrchestrator
{
    private readonly IBinanceFuturesService _binanceService;
    private readonly TradeLogService _tradeLogService;
    private readonly NotificationService _notificationService;
    private readonly Action<LogMessage> _logCallback;

    public TradingOrchestrator(
        IBinanceFuturesService binanceService,
        TradeLogService tradeLogService,
        NotificationService notificationService,
        Action<LogMessage> logCallback)
    {
        _binanceService = binanceService;
        _tradeLogService = tradeLogService;
        _notificationService = notificationService;
        _logCallback = logCallback;
    }

    public async Task ScanAsync(
        AppConfig config,
        ObservableCollection<AccountRuntimeState> runtimeStates,
        Func<Guid, Task> positionRefresh,
        Action<Guid, decimal>? equityCallback = null,
        CancellationToken cancellationToken = default)
    {
        var tickers = await _binanceService.GetTickersAsync(cancellationToken);
        var candidates = tickers
            .Where(item => item.DropPercent >= config.Strategy.TriggerDropPercent)
            .OrderByDescending(item => item.DropPercent)
            .ToList();

        Log("INFO", "SYSTEM", $"扫描到 {candidates.Count} 个触发品种，阈值 {config.Strategy.TriggerDropPercent}% 。");

        var buyResults = new List<TradeExecutionResult>();
        var tpResults = new List<TradeExecutionResult>();
        var closeAllResults = new List<TradeExecutionResult>();

        foreach (var account in config.Accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var runtime = runtimeStates.FirstOrDefault(item => item.AccountId == account.Id);
            if (runtime is null)
            {
                runtime = new AccountRuntimeState { AccountId = account.Id };
                Application.Current.Dispatcher.Invoke(() => runtimeStates.Add(runtime));
            }

            // 先读取账户权益用于计算净值。
            // 这一步必须放在交易逻辑之前：否则某个账户在下单/查持仓时抛异常，
            // 会导致本轮扫描中断，排在它后面的账户既拿不到权益、也不会写入净值快照。
            try
            {
                var equity = await _binanceService.GetAccountEquityAsync(account, cancellationToken);
                runtime.AccountEquity = equity;
                runtime.HasEquity = true;
                equityCallback?.Invoke(account.Id, equity);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("WARN", account.AccountName, $"读取账户权益失败，净值暂不更新：{ex.Message}");
            }

            // 单个账户的交易逻辑独立兜底，避免一个账户失败拖垮整轮扫描的其他账户
            try
            {
                var positions = await _binanceService.GetPositionsAsync(account, cancellationToken);
                runtime.Positions = positions.ToList();
                runtime.LastScanTime = DateTime.Now;
                runtime.LastPositionCheckTime = DateTime.Now;

                if (account.BuyAmount == 0)
                {
                    await HandleClearAllAsync(account, positions, closeAllResults, cancellationToken);
                }
                else
                {
                    if (account.EnableOpenPosition)
                    {
                        await HandleOpenPositionsAsync(account, config, candidates, positions, buyResults, cancellationToken);
                    }

                    if (account.EnableTakeProfit)
                    {
                        await HandleTakeProfitsAsync(account, config, positions, tpResults, cancellationToken);
                    }
                }

                await positionRefresh(account.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("ERROR", account.AccountName, $"账户处理失败，已跳过该账户并继续处理其他账户：{ex.Message}");
            }
        }

        await FlushNotificationsAsync(config, buyResults, tpResults, closeAllResults, cancellationToken);
    }

    private async Task HandleOpenPositionsAsync(
        AccountConfig account,
        AppConfig config,
        IReadOnlyList<TickerSnapshot> candidates,
        IReadOnlyList<PositionInfo> positions,
        List<TradeExecutionResult> results,
        CancellationToken cancellationToken)
    {
        var unitAmount = account.AllocationParts <= 0
            ? account.BuyAmount
            : decimal.Round(account.BuyAmount / account.AllocationParts, 2, MidpointRounding.AwayFromZero);

        foreach (var candidate in candidates)
        {
            if (positions.Any(position => position.Symbol.Equals(candidate.Symbol, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            try
            {
                await _binanceService.OpenLongPositionAsync(account, candidate.Symbol, unitAmount, cancellationToken);
            }
            catch (PositionLimitExceededException ex)
            {
                // 超过币安单品种持仓上限：跳过该品种，尝试下一个候选。
                // 不抛出，避免连累本账户的止盈处理。
                Log("WARN", account.AccountName, $"跳过 {candidate.Symbol}：{ex.Message}");
                continue;
            }

            var message = $"账户 {account.AccountName} 买入 {candidate.Symbol}，金额 {unitAmount} USDT，触发跌幅 {candidate.DropPercent}% 。";
            await _tradeLogService.WriteAsync(account.AccountName, message);
            Log("TRADE", account.AccountName, message);

            lock (results)
            {
                results.Add(new TradeExecutionResult
                {
                    Symbol = candidate.Symbol,
                    AccountName = account.AccountName,
                    Amount = unitAmount,
                    DropPercent = candidate.DropPercent
                });
            }
            break;
        }
    }

    private async Task HandleTakeProfitsAsync(
        AccountConfig account,
        AppConfig config,
        IReadOnlyList<PositionInfo> positions,
        List<TradeExecutionResult> results,
        CancellationToken cancellationToken)
    {
        // 目标涨幅倍数 = 目标价 / 开仓均价。注意程序固定 1 倍杠杆、逐仓模式，
        // 这里的"倍"是价格倍数而非杠杆倍数，倍数为 N 时对应收益率约为 (N - 1) * 100%。
        // 判定基数使用每个持仓自己的真实开仓成本（EntryPrice * Quantity），
        // 避免用配置里的名义下单额做基数导致取整缺口，出现"价格已到目标却没出局"。
        const decimal relativeTolerance = 0.000001m;

        foreach (var position in positions)
        {
            if (position.Quantity <= 0 || position.EntryPrice <= 0)
            {
                continue;
            }

            var costBasis = position.EntryPrice * position.Quantity;
            var targetValue = decimal.Round(costBasis * config.Strategy.TakeProfitMultiplier, 2, MidpointRounding.AwayFromZero);

            // 相对容差，吸收成交均价末位误差，避免"到价不出局"
            var threshold = targetValue * (1m - relativeTolerance);
            if (position.MarketValue < threshold)
            {
                continue;
            }

            // 单个持仓平仓失败不影响其他持仓的止盈
            try
            {
                await _binanceService.ClosePositionAsync(account, position.Symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log("ERROR", account.AccountName, $"止盈平仓 {position.Symbol} 失败：{ex.Message}");
                continue;
            }

            var message = $"账户 {account.AccountName} 止盈平仓 {position.Symbol}，开仓均价 {position.EntryPrice}，现价 {position.MarkPrice}，" +
                          $"涨幅 {config.Strategy.TakeProfitMultiplier} 倍（浮盈 {position.UnrealizedPnl:F2} USDT，收益率 {position.PnlPercent:F2}%），" +
                          $"当前市值 {position.MarketValue}，目标市值 {targetValue}。";
            await _tradeLogService.WriteAsync(account.AccountName, message);
            Log("TAKE_PROFIT", account.AccountName, message);

            lock (results)
            {
                results.Add(new TradeExecutionResult
                {
                    Symbol = position.Symbol,
                    AccountName = account.AccountName,
                    MarketValue = position.MarketValue,
                    TargetValue = targetValue,
                    EntryPrice = position.EntryPrice,
                    MarkPrice = position.MarkPrice,
                    UnrealizedPnl = position.UnrealizedPnl,
                    PnlPercent = position.PnlPercent,
                    PriceMultiplier = config.Strategy.TakeProfitMultiplier
                });
            }
        }
    }

    private async Task HandleClearAllAsync(
        AccountConfig account,
        IReadOnlyList<PositionInfo> positions,
        List<TradeExecutionResult> results,
        CancellationToken cancellationToken)
    {
        if (positions.Count == 0)
        {
            return;
        }

        var symbols = string.Join("、", positions.Select(p => p.Symbol));
        var message = $"账户 {account.AccountName} 执行一键清仓，共平掉 {positions.Count} 个合约：{symbols}。";
        await _tradeLogService.WriteAsync(account.AccountName, message);
        Log("CLOSE_ALL", account.AccountName, message);

        foreach (var position in positions)
        {
            await _binanceService.ClosePositionAsync(account, position.Symbol, cancellationToken);
            Log("CLOSE_ALL", account.AccountName, $"  已平仓 {position.Symbol}，数量 {position.Quantity}，浮盈 {position.UnrealizedPnl}。");

            lock (results)
            {
                results.Add(new TradeExecutionResult
                {
                    Symbol = position.Symbol,
                    AccountName = account.AccountName,
                    MarketValue = position.MarketValue,
                    TargetValue = 0
                });
            }
        }
    }

    private async Task FlushNotificationsAsync(
        AppConfig config,
        List<TradeExecutionResult> buyResults,
        List<TradeExecutionResult> tpResults,
        List<TradeExecutionResult> closeAllResults,
        CancellationToken cancellationToken)
    {
        var now = DateTime.Now;

        if (buyResults.Count > 0)
        {
            var symbolGroups = buyResults.GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
            var lines = symbolGroups
                .Select(g =>
                {
                    var first = g.First();
                    var accountNames = g.Select(r => r.AccountName).Distinct().ToList();
                    return $"- {g.Key} | 账户数 {accountNames.Count} | 账户 {string.Join("、", accountNames)} | 单账户金额 {first.Amount:F2} USDT | 触发跌幅 {first.DropPercent:F2}%";
                })
                .ToList();
            var message = string.Join("\n", new[]
            {
                "【买入通知】",
                $"时间：{now:yyyy-MM-dd HH:mm:ss}",
                $"本次触发品种数：{symbolGroups.Count}",
                "明细：",
                string.Join("\n", lines)
            });
            await _notificationService.PushAsync(config.Notification, message, cancellationToken);
        }

        if (tpResults.Count > 0)
        {
            var symbolGroups = tpResults.GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
            var lines = symbolGroups
                .Select(g =>
                {
                    var first = g.First();
                    var accountNames = g.Select(r => r.AccountName).Distinct().ToList();
                    return $"- {g.Key} | 账户数 {accountNames.Count} | 账户 {string.Join("、", accountNames)} | 开仓均价 {first.EntryPrice:G} | 现价 {first.MarkPrice:G} | 目标涨幅 {first.PriceMultiplier:G} 倍 | 实际收益率 {first.PnlPercent:F2}% | 浮盈 {first.UnrealizedPnl:F2} USDT | 当前市值 {first.MarketValue:F2} USDT | 目标市值 {first.TargetValue:F2} USDT";
                })
                .ToList();
            var message = string.Join("\n", new[]
            {
                "【止盈通知】",
                $"时间：{now:yyyy-MM-dd HH:mm:ss}",
                $"本次止盈品种数：{symbolGroups.Count}",
                "明细：",
                string.Join("\n", lines)
            });
            await _notificationService.PushAsync(config.Notification, message, cancellationToken);
        }

        if (closeAllResults.Count > 0)
        {
            var symbolGroups = closeAllResults.GroupBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
            var lines = symbolGroups
                .Select(g =>
                {
                    var first = g.First();
                    var accountNames = g.Select(r => r.AccountName).Distinct().ToList();
                    return $"- {g.Key} | 账户数 {accountNames.Count} | 账户 {string.Join("、", accountNames)} | 平仓时市值 {first.MarketValue:F2} USDT";
                })
                .ToList();
            var message = string.Join("\n", new[]
            {
                "【一键清仓通知】",
                $"时间：{now:yyyy-MM-dd HH:mm:ss}",
                $"本次清仓品种数：{symbolGroups.Count}",
                "明细：",
                string.Join("\n", lines)
            });
            await _notificationService.PushAsync(config.Notification, message, cancellationToken);
        }
    }

    private void Log(string level, string accountName, string message)
    {
        _logCallback(new LogMessage
        {
            Timestamp = DateTime.Now,
            Level = level,
            AccountName = accountName,
            Message = message
        });
    }
}
