namespace PickMoney.App.Models;

/// <summary>
/// 币安单品种最大允许持仓信息（来自 /fapi/v1/leverageBracket）。
/// 币安 USDⓈ-M 按名义金额（notional）分层给出每个 symbol 的上限，超过即报 -2027。
/// </summary>
public class PositionLimitInfo
{
    public string Symbol { get; set; } = string.Empty;

    /// <summary>
    /// 最大允许的名义金额（USDT）。
    /// 这是币安档位里真正生效的上限，与价格无关，可直接缓存。
    /// </summary>
    public decimal NotionalCap { get; set; }

    /// <summary>该上限对应的杠杆倍数</summary>
    public decimal Leverage { get; set; }

    /// <summary>上限对应的初始保证金率（百分比）</summary>
    public decimal InitialMarginPercent { get; set; }

    /// <summary>该 symbol 是否有有效的持仓上限信息</summary>
    public bool HasLimit => NotionalCap > 0;

    /// <summary>
    /// 按当前价格换算出的最大允许持仓张数。
    /// </summary>
    public decimal GetMaxQuantity(decimal price)
    {
        if (!HasLimit || price <= 0)
        {
            return 0m;
        }

        return decimal.Round(NotionalCap / price, 4, MidpointRounding.AwayFromZero);
    }

    /// <summary>生成可读的限额提示</summary>
    public string Describe()
    {
        if (!HasLimit)
        {
            return "未获取到持仓上限";
        }

        return $"最大允许名义金额 {NotionalCap:F2} USDT（杠杆 {Leverage:0.##} 倍档位）";
    }
}
