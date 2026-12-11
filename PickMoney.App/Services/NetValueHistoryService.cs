using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using PickMoney.App.Models;

namespace PickMoney.App.Services;

/// <summary>
/// 账户每日净值/权益历史的本地存储。
/// 每个账户一个 JSON 文件，按天覆盖写入（同一天只保留一条收盘快照）。
/// </summary>
public sealed class NetValueHistoryService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _historyDirectory;

    /// <summary>
    /// 按账户串行化所有读改写操作。
    /// 关键：同一个账户的"读取-修改-保存"必须是一个原子操作。
    /// 否则并发写入时（比如扫描记录今天 + 补记昨天同时进行），
    /// 后写入的一方会基于旧快照覆盖掉另一方刚写入的记录，造成历史丢失。
    /// </summary>
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _accountGates = new();

    private readonly SemaphoreSlim _fileGate = new(1, 1);

    public NetValueHistoryService(string baseDirectory)
    {
        _historyDirectory = Path.Combine(baseDirectory, "history");
    }

    /// <summary>
    /// 记录当天的净值与权益。同一天重复记录会覆盖当天已有的快照。
    /// </summary>
    public Task RecordAsync(Guid accountId, string accountName, decimal initialCapital, decimal equity, CancellationToken cancellationToken = default)
    {
        return RecordAsync(accountId, accountName, initialCapital, equity, DateOnly.FromDateTime(DateTime.Now), cancellationToken);
    }

    /// <summary>
    /// 记录指定日期的净值与权益。同一天重复记录会覆盖当天已有的快照。
    /// </summary>
    public async Task RecordAsync(Guid accountId, string accountName, decimal initialCapital, decimal equity, DateOnly date, CancellationToken cancellationToken = default)
    {
        if (initialCapital <= 0)
        {
            // 未配置初始资金时无法计算净值，不记录
            return;
        }

        var gate = _accountGates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // 读取-修改-保存全程持锁，避免并发覆盖
            var history = await LoadInternalAsync(accountId, cancellationToken);

            var netValue = equity / initialCapital;
            var now = DateTime.Now;

            var existing = history.Records.FirstOrDefault(item => item.Date == date);
            if (existing is null)
            {
                existing = new DailyNetValueRecord { Date = date };
                history.Records.Add(existing);
            }

            existing.Equity = equity;
            existing.NetValue = netValue;
            existing.RecordedAt = now;

            // 分时快照按 8 小时时段分桶（0-8 / 8-16 / 16-24），每天最多 3 个点。
            // 同一时段内重复记录只覆盖该时段，不再按分钟堆积。
            var slotIndex = now.Hour / 8;
            existing.IntradayPoints ??= new List<IntradayNetValuePoint>();
            var slot = existing.IntradayPoints.FirstOrDefault(item => item.Hour / 8 == slotIndex);
            if (slot is null)
            {
                existing.IntradayPoints.Add(new IntradayNetValuePoint
                {
                    Hour = slotIndex * 8,
                    Minute = 0,
                    Equity = equity,
                    NetValue = netValue,
                    RecordedAt = now
                });
            }
            else
            {
                slot.Hour = slotIndex * 8;
                slot.Minute = 0;
                slot.Equity = equity;
                slot.NetValue = netValue;
                slot.RecordedAt = now;
            }

            existing.IntradayPoints = existing.IntradayPoints
                .OrderBy(item => item.Hour)
                .ThenBy(item => item.Minute)
                .ToList();

            history.AccountName = accountName;
            history.InitialCapital = initialCapital;

            // 保持按日期升序
            history.Records = history.Records.OrderBy(item => item.Date).ToList();

            await SaveInternalAsync(accountId, history);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>读取指定账户的历史记录</summary>
    public async Task<AccountNetValueHistory> LoadAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var gate = _accountGates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await LoadInternalAsync(accountId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AccountNetValueHistory> LoadInternalAsync(Guid accountId, CancellationToken cancellationToken)
    {
        var path = GetPath(accountId);

        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path))
            {
                return new AccountNetValueHistory { AccountId = accountId };
            }

            var raw = await File.ReadAllTextAsync(path, cancellationToken);
            var history = JsonSerializer.Deserialize<AccountNetValueHistory>(raw, JsonOptions);
            if (history is null)
            {
                return new AccountNetValueHistory { AccountId = accountId };
            }

            history.AccountId = accountId;
            history.Records = history.Records.OrderBy(item => item.Date).ToList();
            return history;
        }
        catch
        {
            // 文件损坏时按空历史处理，不影响主流程
            return new AccountNetValueHistory { AccountId = accountId };
        }
        finally
        {
            _fileGate.Release();
        }
    }

    private async Task SaveInternalAsync(Guid accountId, AccountNetValueHistory history)
    {
        var path = GetPath(accountId);
        Directory.CreateDirectory(_historyDirectory);

        await _fileGate.WaitAsync();
        try
        {
            var json = JsonSerializer.Serialize(history, JsonOptions);
            await File.WriteAllTextAsync(path, json);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    private string GetPath(Guid accountId)
    {
        return Path.Combine(_historyDirectory, $"{accountId:N}.json");
    }
}
