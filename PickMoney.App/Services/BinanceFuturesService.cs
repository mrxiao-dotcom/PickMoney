using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PickMoney.App.Models;

namespace PickMoney.App.Services;

public sealed class BinanceFuturesService : IBinanceFuturesService, IDisposable
{
    private const string BaseUrl = "https://fapi.binance.com";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, decimal> _symbolStepSizeCache = new(StringComparer.OrdinalIgnoreCase);

    // 持仓上限本地缓存，避免每次下单都调用一次 leverageBracket 签名接口
    private readonly PositionLimitCacheService? _positionLimitCache;

    // 已完成保证金类型/杠杆设置的 symbol。稳态下每次下单只需 1 个请求，
    // 避免重复调用 marginType / leverage 触发币安的 -4192 冷静期。
    private readonly ConcurrentDictionary<string, bool> _symbolSetupCache = new(StringComparer.OrdinalIgnoreCase);

    // 每个 symbol 上一次交易类请求的时间，用于同 symbol 请求间隔节流。
    private readonly ConcurrentDictionary<string, long> _lastTradeRequestTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _throttleGate = new();

    private const int CoolingOffErrorCode = -4192;
    private const int MaxCoolingOffRetries = 3;
    private static readonly TimeSpan CoolingOffWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SameSymbolMinInterval = TimeSpan.FromSeconds(2);
    private bool _disposed;

    public BinanceFuturesService(PositionLimitCacheService? positionLimitCache = null)
    {
        _positionLimitCache = positionLimitCache;
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(BaseUrl),
            Timeout = TimeSpan.FromSeconds(20)
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PickMoney/1.0");
    }

    public async Task<IReadOnlyList<TickerSnapshot>> GetTickersAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync("/fapi/v1/ticker/24hr", cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();

        var items = JsonSerializer.Deserialize<List<Ticker24HrDto>>(content, JsonOptions) ?? new List<Ticker24HrDto>();
        return items
            .Where(item => item.Symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase))
            .Where(item => item.LastPrice > 0 && item.OpenPrice > 0)
            .Select(item => new TickerSnapshot
            {
                Symbol = item.Symbol,
                LastPrice = item.LastPrice,
                OpenPrice = item.OpenPrice,
                DropPercent = item.OpenPrice <= 0
                    ? 0
                    : decimal.Round(((item.OpenPrice - item.LastPrice) / item.OpenPrice) * 100m, 2, MidpointRounding.AwayFromZero)
            })
            .Where(item => item.DropPercent > 0)
            .ToList();
    }

    public async Task<IReadOnlyList<PositionInfo>> GetPositionsAsync(AccountConfig account, CancellationToken cancellationToken = default)
    {
        var payload = await SendSignedAsync(
            account,
            HttpMethod.Get,
            "/fapi/v2/positionRisk",
            new Dictionary<string, string>(),
            cancellationToken);

        var positions = JsonSerializer.Deserialize<List<PositionRiskDto>>(payload, JsonOptions) ?? new List<PositionRiskDto>();
        return positions
            .Where(item => item.PositionAmt != 0)
            .Select(item =>
            {
                var quantity = Math.Abs(item.PositionAmt);
                var marketValue = decimal.Round(Math.Abs(item.MarkPrice * quantity), 2, MidpointRounding.AwayFromZero);
                var pnlPercent = item.EntryPrice == 0 || quantity == 0
                    ? 0
                    : decimal.Round((item.UnRealizedProfit / (item.EntryPrice * quantity)) * 100m, 2, MidpointRounding.AwayFromZero);

                return new PositionInfo
                {
                    Symbol = item.Symbol,
                    Quantity = quantity,
                    EntryPrice = item.EntryPrice,
                    MarkPrice = item.MarkPrice,
                    MarketValue = marketValue,
                    UnrealizedPnl = item.UnRealizedProfit,
                    PnlPercent = pnlPercent
                };
            })
            .ToList();
    }

    /// <summary>
    /// 查询某 symbol 的最大允许持仓（/fapi/v1/leverageBracket）。
    /// 优先使用本地缓存；未命中缓存时才调用接口，并把结果写入本地缓存。
    /// </summary>
    public async Task<PositionLimitInfo> GetPositionLimitAsync(AccountConfig account, string symbol, CancellationToken cancellationToken = default)
    {
        if (_positionLimitCache is not null)
        {
            var cached = _positionLimitCache.TryGet(symbol);
            if (cached is not null)
            {
                return cached;
            }
        }

        // 带上 symbol 参数，只返回该 symbol 的档位（不带参数会返回全部 symbol，响应体很大）
        var payload = await SendSignedAsync(
            account,
            HttpMethod.Get,
            "/fapi/v1/leverageBracket",
            new Dictionary<string, string>
            {
                ["symbol"] = symbol
            },
            cancellationToken);

        // 带 symbol 参数时币安返回的是对象数组；不带参数时返回全部 symbol 的对象数组。
        // 两种情况都用"能解析出 brackets 数组"为准做兼容处理。
        var brackets = ParseLeverageBrackets(payload);
        var bracket = brackets.FirstOrDefault(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (bracket is null)
        {
            return new PositionLimitInfo { Symbol = symbol };
        }

        // 币安 USDⓈ-M 的 /fapi/v1/leverageBracket 档位字段是
        // bracket / initialLeverage / notionalCap / notionalFloor / maintMarginRatio / cum，
        // 没有 maxQty 字段（maxQty/qtyCap 是 COIN-M 合约的字段）。
        // 档位按名义金额分层，initialLeverage 是该层允许的"最大杠杆"，
        // 账户设置 1 倍杠杆时适用的是 initialLeverage == 1 的那一档，
        // 其 notionalCap 就是该 symbol 的最大允许持仓名义金额。
        var tiers = bracket.Brackets?
            .Where(tier => tier.NotionalCap > 0)
            .OrderBy(tier => tier.NotionalCap)
            .ToList();

        if (tiers is null || tiers.Count == 0)
        {
            return new PositionLimitInfo { Symbol = symbol };
        }

        // 优先取"最大杠杆恰好为 1 倍"的档位（即 1 倍杠杆下的名义上限）
        var activeTier = tiers.FirstOrDefault(tier => tier.InitialLeverage == 1m)
            ?? tiers.Where(tier => tier.InitialLeverage >= 1m).OrderBy(tier => tier.NotionalCap).LastOrDefault()
            ?? tiers[^1];

        var limit = new PositionLimitInfo
        {
            Symbol = symbol,
            NotionalCap = activeTier.NotionalCap,
            Leverage = activeTier.InitialLeverage,
            // 1 倍杠杆下初始保证金率即 100%
            InitialMarginPercent = activeTier.InitialLeverage > 0
                ? decimal.Round(100m / activeTier.InitialLeverage, 2, MidpointRounding.AwayFromZero)
                : 0m
        };

        if (_positionLimitCache is not null)
        {
            await _positionLimitCache.SetAsync(symbol, limit.NotionalCap, limit.Leverage, limit.InitialMarginPercent);
        }

        return limit;
    }

    public async Task<decimal> GetAccountEquityAsync(AccountConfig account, CancellationToken cancellationToken = default)
    {
        var payload = await SendSignedAsync(
            account,
            HttpMethod.Get,
            "/fapi/v2/account",
            new Dictionary<string, string>(),
            cancellationToken);

        var accountInfo = JsonSerializer.Deserialize<FuturesAccountDto>(payload, JsonOptions);
        return accountInfo?.TotalMarginBalance ?? 0m;
    }

    public async Task<AccountAssetSummary> GetAccountAssetSummaryAsync(AccountConfig account, CancellationToken cancellationToken = default)
    {
        var payload = await SendSignedAsync(
            account,
            HttpMethod.Get,
            "/fapi/v2/account",
            new Dictionary<string, string>(),
            cancellationToken);

        var accountInfo = JsonSerializer.Deserialize<FuturesAccountDto>(payload, JsonOptions);
        var positions = await GetPositionsAsync(account, cancellationToken);

        return new AccountAssetSummary
        {
            AccountEquity = decimal.Round(accountInfo?.TotalMarginBalance ?? 0m, 2, MidpointRounding.AwayFromZero),
            WalletBalance = decimal.Round(accountInfo?.TotalWalletBalance ?? 0m, 2, MidpointRounding.AwayFromZero),
            AvailableBalance = decimal.Round(accountInfo?.AvailableBalance ?? 0m, 2, MidpointRounding.AwayFromZero),
            UnrealizedProfit = decimal.Round(accountInfo?.TotalUnrealizedProfit ?? 0m, 2, MidpointRounding.AwayFromZero),
            PositionMarketValue = decimal.Round(positions.Sum(item => item.MarketValue), 2, MidpointRounding.AwayFromZero),
            PositionSymbolCount = positions.Count
        };
    }

    public async Task OpenLongPositionAsync(AccountConfig account, string symbol, decimal notionalAmount, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(account.ApiKey) || string.IsNullOrWhiteSpace(account.SecretKey))
        {
            throw new InvalidOperationException($"账户 {account.AccountName} 缺少实盘 API Key 或 Secret Key。");
        }

        await EnsureSymbolSetupAsync(account, symbol, cancellationToken);

        var ticker = await GetPriceAsync(symbol, cancellationToken);
        if (ticker <= 0)
        {
            throw new InvalidOperationException($"无法获取 {symbol} 最新价格，取消开仓。");
        }

        var rawQuantity = notionalAmount / ticker;
        var quantity = await NormalizeOrderQuantityAsync(symbol, rawQuantity, cancellationToken);
        if (quantity <= 0)
        {
            throw new InvalidOperationException($"账户 {account.AccountName} 的下单数量无效，请检查单币金额设置。当前品种最小下单步长可能大于可买数量。");
        }

        await EnsureWithinPositionLimitAsync(account, symbol, quantity, cancellationToken);

        try
        {
            await SendSignedAsync(
                account,
                HttpMethod.Post,
                "/fapi/v1/order",
                new Dictionary<string, string>
                {
                    ["symbol"] = symbol,
                    ["side"] = "BUY",
                    ["type"] = "MARKET",
                    ["quantity"] = quantity.ToString(CultureInfo.InvariantCulture),
                    ["positionSide"] = "BOTH"
                },
                cancellationToken);
        }
        catch (PositionLimitExceededException)
        {
            // 实际撞到 -2027 说明上限判断有偏差，作废该 symbol 的缓存，下次重新拉取
            if (_positionLimitCache is not null)
            {
                await _positionLimitCache.InvalidateAsync(symbol);
            }

            // 自动降量重试：按币安给出的上限裁剪数量后重试一次
            var reduced = await TryReduceQuantityToFitLimitAsync(account, symbol, quantity, cancellationToken);
            if (reduced is null)
            {
                throw;
            }

            await SendSignedAsync(
                account,
                HttpMethod.Post,
                "/fapi/v1/order",
                new Dictionary<string, string>
                {
                    ["symbol"] = symbol,
                    ["side"] = "BUY",
                    ["type"] = "MARKET",
                    ["quantity"] = reduced.Value.ToString(CultureInfo.InvariantCulture),
                    ["positionSide"] = "BOTH"
                },
                cancellationToken);

            throw new PositionLimitExceededException(
                $"账户 {account.AccountName} {symbol} 已按币安持仓上限自动缩减下单数量至 {reduced.Value:0.####} 张（原 {quantity:0.####} 张）。");
        }
    }

    /// <summary>
    /// 撞到 -2027 后，按币安给出的最大持仓上限裁剪下单数量。
    /// 裁剪后仍需考虑账户已有持仓，超出部分不可下单。
    /// 裁剪结果无效（<=0 或与原数量相同）时返回 null，交给上层报错。
    /// </summary>
    private async Task<decimal?> TryReduceQuantityToFitLimitAsync(
        AccountConfig account,
        string symbol,
        decimal originalQuantity,
        CancellationToken cancellationToken)
    {
        try
        {
            var notionalCap = await GetMaxNotionalValueAsync(account, symbol, cancellationToken);
            if (notionalCap <= 0)
            {
                return null;
            }

            var price = await GetPriceAsync(symbol, cancellationToken);
            if (price <= 0)
            {
                return null;
            }

            // 扣除已有持仓占用的名义金额
            var currentNotional = 0m;
            try
            {
                var positions = await GetPositionsAsync(account, cancellationToken);
                var current = positions
                    .FirstOrDefault(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
                if (current is not null)
                {
                    var markPrice = current.MarkPrice > 0 ? current.MarkPrice : price;
                    currentNotional = current.Quantity * markPrice;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 查不到持仓时保守处理：按无持仓计算
            }

            var availableNotional = notionalCap - currentNotional;
            if (availableNotional <= 0)
            {
                return null;
            }

            var allowedQuantity = decimal.Round(availableNotional / price, 8, MidpointRounding.AwayFromZero);
            var normalized = await NormalizeOrderQuantityAsync(symbol, allowedQuantity, cancellationToken);

            if (normalized <= 0 || normalized >= originalQuantity)
            {
                return null;
            }

            return normalized;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task ClosePositionAsync(AccountConfig account, string symbol, CancellationToken cancellationToken = default)
    {
        var positions = await GetPositionsAsync(account, cancellationToken);
        var target = positions.FirstOrDefault(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        if (target is null || target.Quantity <= 0)
        {
            return;
        }

        var normalizedQuantity = await NormalizeOrderQuantityAsync(symbol, target.Quantity, cancellationToken);
        if (normalizedQuantity <= 0)
        {
            return;
        }

        await SendSignedAsync(
            account,
            HttpMethod.Post,
            "/fapi/v1/order",
            new Dictionary<string, string>
            {
                ["symbol"] = symbol,
                ["side"] = "SELL",
                ["type"] = "MARKET",
                ["quantity"] = normalizedQuantity.ToString(CultureInfo.InvariantCulture),
                ["reduceOnly"] = "true"
            },
            cancellationToken);
    }

    private async Task<decimal> GetPriceAsync(string symbol, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync($"/fapi/v1/ticker/price?symbol={Uri.EscapeDataString(symbol)}", cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();

        var dto = JsonSerializer.Deserialize<SymbolPriceDto>(content, JsonOptions);
        return dto?.Price ?? 0m;
    }

    private async Task<decimal> NormalizeOrderQuantityAsync(string symbol, decimal quantity, CancellationToken cancellationToken)
    {
        if (quantity <= 0)
        {
            return 0m;
        }

        var stepSize = await GetSymbolStepSizeAsync(symbol, cancellationToken);
        if (stepSize <= 0)
        {
            return quantity;
        }

        var steps = decimal.Floor(quantity / stepSize);
        if (steps <= 0)
        {
            return 0m;
        }

        var normalized = steps * stepSize;
        return decimal.Parse(normalized.ToString("0.###############################", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    private async Task<decimal> GetSymbolStepSizeAsync(string symbol, CancellationToken cancellationToken)
    {
        if (_symbolStepSizeCache.TryGetValue(symbol, out var cachedStepSize))
        {
            return cachedStepSize;
        }

        using var response = await _httpClient.GetAsync($"/fapi/v1/exchangeInfo?symbol={Uri.EscapeDataString(symbol)}", cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        response.EnsureSuccessStatusCode();

        var dto = JsonSerializer.Deserialize<ExchangeInfoDto>(content, JsonOptions);
        var stepSize = dto?.Symbols?
            .FirstOrDefault(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))?
            .Filters?
            .FirstOrDefault(item => item.FilterType.Equals("LOT_SIZE", StringComparison.OrdinalIgnoreCase))?
            .StepSize ?? 0m;

        _symbolStepSizeCache[symbol] = stepSize;
        return stepSize;
    }

    /// <summary>
    /// 下单前校验：本次下单后该 symbol 的累计持仓是否超过币安按杠杆档位给出的最大允许持仓。
    /// 超限时抛出可读错误，避免直接撞上 -2027。
    /// </summary>
    private async Task EnsureWithinPositionLimitAsync(AccountConfig account, string symbol, decimal orderQuantity, CancellationToken cancellationToken)
    {
        // 优先使用币安自己算出的上限（POST /fapi/v1/leverage 响应里的 maxNotionalValue），
        // 这是币安按当前杠杆档位算出的权威值，不用自己解析 leverageBracket。
        var notionalCap = await GetMaxNotionalValueAsync(account, symbol, cancellationToken);

        if (notionalCap <= 0)
        {
            // 拿不到上限时退回到 leverageBracket 解析
            PositionLimitInfo limit;
            try
            {
                limit = await GetPositionLimitAsync(account, symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 查询失败不阻断下单，交由币安最终判定
                return;
            }

            if (!limit.HasLimit)
            {
                return;
            }

            notionalCap = limit.NotionalCap;
        }

        // 币安的 -2027 是按"名义金额"（数量 × 标记价）判定的，不是按张数。
        // 同样 100 张，价格翻倍就可能超限，因此必须换算成名义金额比较。
        var price = await GetPriceAsync(symbol, cancellationToken);
        if (price <= 0)
        {
            return;
        }

        var currentNotional = 0m;
        try
        {
            var positions = await GetPositionsAsync(account, cancellationToken);
            var current = positions
                .FirstOrDefault(item => item.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            if (current is not null)
            {
                // 优先用持仓自身的标记价，没有则用最新价
                var markPrice = current.MarkPrice > 0 ? current.MarkPrice : price;
                currentNotional = current.Quantity * markPrice;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 持仓查询失败时按"无持仓"估算，仅作保守提示
        }

        var orderNotional = orderQuantity * price;
        var totalNotional = currentNotional + orderNotional;

        if (totalNotional <= notionalCap)
        {
            return;
        }

        var maxQuantity = decimal.Round(notionalCap / price, 4, MidpointRounding.AwayFromZero);
        throw new PositionLimitExceededException(
            $"账户 {account.AccountName} {symbol} 持仓名义金额将达 {totalNotional:F2} USDT，超过币安最大允许 {notionalCap:F2} USDT" +
            $"（当前 1 倍杠杆，约 {maxQuantity:0.####} 张）。请减少单币金额或先平掉部分持仓。");
    }

    /// <summary>
    /// 确保 symbol 已设置为逐仓 + 1 倍杠杆。
    /// 成功后写入缓存，后续同 symbol 的下单不再重复调用这两个接口。
    /// </summary>
    private async Task EnsureSymbolSetupAsync(AccountConfig account, string symbol, CancellationToken cancellationToken)
    {
        if (_symbolSetupCache.ContainsKey(symbol))
        {
            return;
        }

        await EnsureIsolatedMarginAsync(account, symbol, cancellationToken);
        await EnsureLeverageAsync(account, symbol, cancellationToken);
        _symbolSetupCache[symbol] = true;
    }

    private async Task EnsureIsolatedMarginAsync(AccountConfig account, string symbol, CancellationToken cancellationToken)
    {
        try
        {
            await SendSignedAsync(
                account,
                HttpMethod.Post,
                "/fapi/v1/marginType",
                new Dictionary<string, string>
                {
                    ["symbol"] = symbol,
                    ["marginType"] = "ISOLATED"
                },
                cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("No need to change margin type", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    private Task EnsureLeverageAsync(AccountConfig account, string symbol, CancellationToken cancellationToken)
    {
        return SendSignedAsync(
            account,
            HttpMethod.Post,
            "/fapi/v1/leverage",
            new Dictionary<string, string>
            {
                ["symbol"] = symbol,
                ["leverage"] = "1"
            },
            cancellationToken);
    }

    /// <summary>
    /// 获取币安自己算出的「当前杠杆下最大允许持仓名义金额」。
    /// POST /fapi/v1/leverage 的响应里直接带 maxNotionalValue，
    /// 这是币安按当前杠杆档位算出的权威上限，比自己解析 leverageBracket 更可靠。
    /// </summary>
    private async Task<decimal> GetMaxNotionalValueAsync(AccountConfig account, string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var payload = await SendSignedAsync(
                account,
                HttpMethod.Post,
                "/fapi/v1/leverage",
                new Dictionary<string, string>
                {
                    ["symbol"] = symbol,
                    ["leverage"] = "1"
                },
                cancellationToken);

            var dto = JsonSerializer.Deserialize<LeverageChangeDto>(payload, JsonOptions);
            return dto?.MaxNotionalValue ?? 0m;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 查询失败不阻断下单，交由币安最终判定
            return 0m;
        }
    }

    private async Task<string> SendSignedAsync(
        AccountConfig account,
        HttpMethod method,
        string path,
        IDictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(account.ApiKey) || string.IsNullOrWhiteSpace(account.SecretKey))
        {
            throw new InvalidOperationException($"账户 {account.AccountName} 缺少实盘 API Key 或 Secret Key。");
        }

        var symbol = parameters.TryGetValue("symbol", out var symbolValue) ? symbolValue : null;

        // 交易类请求按 symbol 节流：币安对同一 symbol 的连续下单/撤单会触发 -4192 冷静期。
        if (!string.IsNullOrWhiteSpace(symbol) && IsTradePath(path))
        {
            await ThrottleAsync(symbol, cancellationToken);
        }

        for (var attempt = 0; ; attempt++)
        {
            var (isSuccess, content) = await SendSignedCoreAsync(account, method, path, parameters, cancellationToken);

            if (isSuccess || !IsCoolingOffResponse(content))
            {
                if (!isSuccess)
                {
                    throw BuildRequestFailureException(account, content);
                }

                return content;
            }

            if (attempt >= MaxCoolingOffRetries)
            {
                throw new InvalidOperationException(
                    $"Binance 实盘请求失败：账户 {account.AccountName} 在 {path} 上连续触发冷静期（-4192），已重试 {MaxCoolingOffRetries} 次仍未成功。{content}");
            }

            await Task.Delay(CoolingOffWait, cancellationToken);
        }
    }

    private async Task<(bool IsSuccess, string Content)> SendSignedCoreAsync(
        AccountConfig account,
        HttpMethod method,
        string path,
        IDictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        var allParameters = new Dictionary<string, string>(parameters)
        {
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["recvWindow"] = "5000"
        };

        var queryString = string.Join("&", allParameters.Select(item => $"{item.Key}={Uri.EscapeDataString(item.Value)}"));
        var signature = Sign(queryString, account.SecretKey);
        var requestUri = $"{path}?{queryString}&signature={signature}";

        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", account.ApiKey);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.IsSuccessStatusCode, content);
    }

    /// <summary>
    /// 解析 /fapi/v1/leverageBracket 的响应。
    /// 兼容数组形式 [{"symbol":..,"brackets":[..]}] 与单个对象形式 {"symbol":..,"brackets":[..]}。
    /// </summary>
    private static List<LeverageBracketDto> ParseLeverageBrackets(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                return JsonSerializer.Deserialize<List<LeverageBracketDto>>(payload, JsonOptions)
                    ?? new List<LeverageBracketDto>();
            }

            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var single = JsonSerializer.Deserialize<LeverageBracketDto>(payload, JsonOptions);
                return single is null
                    ? new List<LeverageBracketDto>()
                    : new List<LeverageBracketDto> { single };
            }

            return new List<LeverageBracketDto>();
        }
        catch
        {
            return new List<LeverageBracketDto>();
        }
    }

    private static Exception BuildRequestFailureException(AccountConfig account, string content)
    {
        // 币安返回的 code 是数字（{"code":-2027,...}），不是字符串。
        // 之前用 "-2027"（带引号）匹配，永远匹配不上真实响应，
        // 导致 -2027 / -2019 无法被识别成对应异常类型。
        var code = ExtractErrorCode(content);

        // -2019 Margin is insufficient. 需要单独识别，便于上层按"余额不足"降级处理
        if (code == -2019)
        {
            return new InsufficientMarginException(
                $"账户 {account.AccountName} 保证金不足（-2019）：{content}");
        }

        // -2027 Exceeded the maximum allowable position at current leverage.
        // 币安按杠杆档位设置的单品种持仓上限，重试无意义。
        if (code == -2027)
        {
            return new PositionLimitExceededException(
                $"账户 {account.AccountName} 持仓超过币安最大允许持仓（-2027）：{content}");
        }

        return new InvalidOperationException($"Binance 实盘请求失败：{content}");
    }

    /// <summary>
    /// 从币安错误响应中解析 code 字段。
    /// 兼容 {"code":-2027} 与 {"code":"-2027"} 两种写法。
    /// </summary>
    private static int? ExtractErrorCode(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!document.RootElement.TryGetProperty("code", out var codeElement))
            {
                return null;
            }

            return codeElement.ValueKind switch
            {
                JsonValueKind.Number => codeElement.TryGetInt32(out var number) ? number : null,
                JsonValueKind.String => int.TryParse(codeElement.GetString(), out var text) ? text : null,
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 同一 symbol 的交易类请求之间保持最小间隔，避免命中币安 -4192 冷静期。
    /// </summary>
    private async Task ThrottleAsync(string symbol, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.Zero;

        lock (_throttleGate)
        {
            if (_lastTradeRequestTicks.TryGetValue(symbol, out var lastTicks))
            {
                var elapsed = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - lastTicks);
                if (elapsed < SameSymbolMinInterval)
                {
                    delay = SameSymbolMinInterval - elapsed;
                }
            }

            // 预占时间戳，避免并发请求同时通过检查
            _lastTradeRequestTicks[symbol] = DateTime.UtcNow.Ticks + delay.Ticks;
        }

        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTradePath(string path)
    {
        return path.StartsWith("/fapi/v1/order", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/fapi/v1/marginType", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/fapi/v1/leverage", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCoolingOffResponse(string content)
    {
        // 同样需要按数字解析 code，币安返回 {"code":-4192,...}
        if (ExtractErrorCode(content) == CoolingOffErrorCode)
        {
            return true;
        }

        return content.Contains("Cooling-off Period", StringComparison.OrdinalIgnoreCase);
    }

    private static string Sign(string payload, string secretKey)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _httpClient.Dispose();
        _disposed = true;
    }

    private sealed class Ticker24HrDto
    {
        public string Symbol { get; set; } = string.Empty;
        public decimal LastPrice { get; set; }
        public decimal OpenPrice { get; set; }
    }

    private sealed class PositionRiskDto
    {
        public string Symbol { get; set; } = string.Empty;
        public decimal PositionAmt { get; set; }
        public decimal EntryPrice { get; set; }
        public decimal MarkPrice { get; set; }
        public decimal UnRealizedProfit { get; set; }
    }

    private sealed class LeverageChangeDto
    {
        /// <summary>
        /// 币安按当前杠杆算出的最大允许持仓名义金额（USDT）。
        /// </summary>
        public decimal MaxNotionalValue { get; set; }
    }

    private sealed class LeverageBracketDto
    {
        public string Symbol { get; set; } = string.Empty;
        public List<LeverageBracketTierDto>? Brackets { get; set; }
    }

    private sealed class LeverageBracketTierDto
    {
        public decimal Bracket { get; set; }
        public decimal InitialLeverage { get; set; }

        /// <summary>
        /// 名义金额上限（USDT）。币安 USDⓈ-M 的档位用 notionalCap 而非 maxQty。
        /// </summary>
        public decimal NotionalCap { get; set; }
        public decimal NotionalFloor { get; set; }

        /// <summary>维持保证金率</summary>
        public decimal MaintMarginRatio { get; set; }

        /// <summary>
        /// 初始保证金率。币安 USDⓈ-M 档位里没有这个字段，
        /// 按 1 倍杠杆时初始保证金率 = 100% 推算。
        /// </summary>
        public decimal InitialMargin { get; set; }
    }

    private sealed class FuturesAccountDto
    {
        public decimal TotalWalletBalance { get; set; }
        public decimal TotalMarginBalance { get; set; }
        public decimal TotalUnrealizedProfit { get; set; }
        public decimal AvailableBalance { get; set; }
    }

    private sealed class SymbolPriceDto
    {
        public string Symbol { get; set; } = string.Empty;
        public decimal Price { get; set; }
    }

    private sealed class ExchangeInfoDto
    {
        public List<ExchangeInfoSymbolDto> Symbols { get; set; } = new();
    }

    private sealed class ExchangeInfoSymbolDto
    {
        public string Symbol { get; set; } = string.Empty;
        public List<SymbolFilterDto> Filters { get; set; } = new();
    }

    private sealed class SymbolFilterDto
    {
        public string FilterType { get; set; } = string.Empty;
        public decimal StepSize { get; set; }
    }
}
