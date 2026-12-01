namespace PickMoney.App.ViewModels;

/// <summary>
/// 净值曲线上的一个数据点。
/// </summary>
public class NetValuePoint
{
    /// <summary>日期</summary>
    public DateOnly Date { get; set; }

    /// <summary>净值</summary>
    public decimal NetValue { get; set; }

    /// <summary>权益</summary>
    public decimal Equity { get; set; }

    /// <summary>是否为分时点（true 时 Date 含具体时刻）</summary>
    public bool IsIntraday { get; set; }

    /// <summary>带时刻的时间戳（用于 X 轴定位与标签）</summary>
    public DateTime Timestamp { get; set; }

    /// <summary>显示用标签</summary>
    public string Label { get; set; } = string.Empty;
}
