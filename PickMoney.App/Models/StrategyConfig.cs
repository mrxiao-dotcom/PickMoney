namespace PickMoney.App.Models;

public class StrategyConfig
{
    public decimal TriggerDropPercent { get; set; } = 3m;
    public decimal TakeProfitMultiplier { get; set; } = 1.03m;
    public int ScanIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// 账户权益刷新间隔（秒）。
    /// 独立于扫描间隔，用于定时刷新账户列表里的权益/净值，避免与交易扫描耦合。
    /// </summary>
    public int EquityRefreshIntervalSeconds { get; set; } = 300;

    /// <summary>
    /// 跌幅榜刷新间隔（秒）。
    /// 独立于扫描间隔，保证不启动扫描时榜单也是最新的。
    /// </summary>
    public int TickerRefreshIntervalSeconds { get; set; } = 60;
}
