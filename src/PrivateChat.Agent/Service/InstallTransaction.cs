using System.Security.AccessControl;
using System.Text.Json;
using Microsoft.Win32;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

// 私有记录保留核对过的旧数据。普通用户只读另一项里的事务号和结果，用于决定是否退出托盘。
internal sealed class InstallTransaction
{
    private const ProductKey Private = ProductKey.Recovery;
    private const ProductKey Public = ProductKey.State;
    public Guid Id { get; init; }
    public byte[]? OriginalServiceAccess { get; init; }
    public string? OriginalImage { get; set; }
    public string? NewImage { get; set; }
    public string? BackupImage { get; set; }
    public required InstalledService Service { get; init; }
    public InstallData.Saved? Previous { get; set; }
    public int? Sas { get; init; }
    public Dictionary<string, SavedValue>? Apps { get; init; }
    public Guid? Marker { get; init; }
    public string? Owner { get; init; }
    public DateTimeOffset? PayloadDeadline { get; init; }
    public bool Handover { get; init; }
    public bool Uninstall { get; init; }
    public bool Deleting { get; set; }
    public bool DeletionPending { get; set; }
    public bool StopAttempted { get; set; }
    public bool MachineSettings { get; set; }
    public bool ChangingService { get; set; }
    public bool ChangingImage { get; set; }
    public bool PublishedForStart { get; set; }
    public string? RestoredData { get; set; }
    public bool RestoredApps { get; set; }
    public bool RestoreBlocked { get; set; }
    public bool ReadyToResume { get; set; }
    public bool UnsafeImageRestored { get; set; }
    public bool UnsafeImageSaved { get; set; }
    public SavedValue? RawSas { get; init; }
    /// <summary>动手之前的本机上限、事件日志来源（服务第一次启动时会写这两样）。FixupsCaptured = false 的旧记录退回时不碰它们。</summary>
    public SavedValue? RawCeiling { get; init; }
    public bool HadEventSource { get; init; }
    public bool FixupsCaptured { get; init; }
    public bool RestoredFixups { get; set; }
    public InstallRecord? Installation { get; set; }
    public bool HadExe { get; init; }
    public bool HadParent { get; init; }
    public bool HadDirectory { get; init; }
    public string? UnsafeProgram { get; init; }
    public string? OriginalIdentity { get; set; }
    public string? StageIdentity { get; set; }
    public string? PlannedAside { get; init; }
    public bool Parked { get; set; }
    public string? Aside { get; set; }
    public string? RecoveryIdentity { get; set; }
    public required string Stage { get; init; }
    public string RecoveryStage { get; init; } = "";
    public required string Backup { get; init; }
    public required string RemovedImage { get; init; }
    public required string UnsafeBackup { get; init; }
    internal string Copy => Path.Combine(ServicePaths.ProgramDir, $"{Id:N}.tmp");
    public string ProgramAside => $"{Path.GetDirectoryName(ServicePaths.ProgramDir)}.{Id:N}.untrusted";

    internal sealed record SavedValue(RegistryValueKind Kind, JsonElement Value)
    {
        internal static SavedValue? Read(RegistryKey? key, string name)
        {
            var value = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return value is null ? null : new(key!.GetValueKind(name), JsonSerializer.SerializeToElement(value));
        }

        internal object Decode() => Kind switch
        {
            RegistryValueKind.MultiString => Value.Deserialize<string[]>()!,
            RegistryValueKind.Binary or RegistryValueKind.None => Value.GetBytesFromBase64(),
            RegistryValueKind.DWord => Value.GetInt32(),
            RegistryValueKind.QWord => Value.GetInt64(),
            RegistryValueKind.String or RegistryValueKind.ExpandString => Value.GetString()!,
            _ => throw new InvalidDataException("应用登记里有不能还原的值"),
        };
    }

    internal sealed record Permit(Guid Transaction, HandoverEndpoint Endpoint, long InstallerCreated, bool Replace);

    // 两项都经 ProductRegistry 开：权限只是不对（比如继承来的默认权限）当场改好，别的账户能改就抛 ProductRegistryException
    private static RegistryKey? OpenRead(ProductKey path) => ProductRegistry.OpenRead(path);

    private static RegistryKey OpenWritable(ProductKey path) => ProductRegistry.OpenWritable(path);

    internal void Save() => Set(Private, "Recovery", JsonSerializer.Serialize(this));
    internal static InstallTransaction? Read()
    {
        using var key = OpenRead(Private);
        return key?.GetValue("Recovery") is string json
            ? JsonSerializer.Deserialize<InstallTransaction>(json) ?? throw new InvalidDataException("恢复记录读不出来") : null;
    }

    internal void Begin(HandoverPayload? payload = null, bool alreadyPresent = false)
    {
        Save();
        if (PayloadDeadline is { } until) Set(Public, Id.ToString("N") + ".until", until.ToUnixTimeSeconds(), RegistryValueKind.QWord);
        if (payload?.RequesterSid is { } requester)
            Set(Public, Id.ToString("N") + ".proof", JsonSerializer.Serialize(new TransferProof(Id, payload.DeviceId, payload.Kind, payload.ServerUrl, requester, alreadyPresent)));
        using var installer = System.Diagnostics.Process.GetCurrentProcess();
        Set(Public, Id.ToString("N") + ".installer", $"{installer.Id}/{installer.StartTime.ToFileTimeUtc()}");
        Set(Public, "Pending", Id.ToString("N"));
        Set(Public, "Current", Id.ToString("N")); // 兼容正在运行的上一版托盘。
    }

    internal static Guid? Current()
    {
        using var key = OpenRead(Public);
        if (key?.GetValue("Pending") is string id) return RecoveryRules.Pending(id, key.GetValue(id) as int?) ? Guid.ParseExact(id, "N") : null;
        return key?.GetValue("Current") is string prior && key.GetValue(prior) is null ? Guid.ParseExact(prior, "N") : null;
    }

    internal static int? Outcome(Guid id)
    {
        using var key = OpenRead(Public);
        return key?.GetValue(id.ToString("N")) as int?;
    }

    internal static TransferProof? Proof(Guid id, bool currentOnly = true)
    {
        using var key = OpenRead(Public);
        var name = id.ToString("N");
        if (key is null || currentOnly && key.GetValue("Latest") as string != name && key.GetValue("Pending") as string != name) return null;
        return key.GetValue(name + ".proof") is string text ? JsonSerializer.Deserialize<TransferProof>(text) : null;
    }

    internal static void RecordAuthentication(TransferProof proof, bool accepted) => Locked(proof.Transaction, () =>
    {
        if (Proof(proof.Transaction, currentOnly: false) == proof && Outcome(proof.Transaction) == InstallerExit.Ok)
            Set(Public, proof.Transaction.ToString("N") + ".proof", JsonSerializer.Serialize(proof with { Accepted = accepted, Rejected = !accepted }));
        return true;
    });

    internal static void Finish(Guid id, int code, HandoverPayload? payload = null)
    {
        using var key = OpenWritable(Public);
        var name = id.ToString("N");
        if (payload?.RequesterSid is { } requester && key.GetValue(name + ".proof") is null)
            key.SetValue(name + ".proof", JsonSerializer.Serialize(new TransferProof(id, payload.DeviceId, payload.Kind, payload.ServerUrl, requester)));
        key.SetValue("Latest", name);
        key.SetValue(name, code);
        key.Flush();
        // 重跑同一笔时不占两个位置。过期结果只能让旧托盘保留凭据。
        var history = (key.GetValue("History") as string[] ?? []).Where(n => n != name).Append(name).TakeLast(64).ToArray();
        key.SetValue("History", history, RegistryValueKind.MultiString);
        key.DeleteValue(name + ".process", false);
        foreach (var value in key.GetValueNames())
        {
            var attempt = value.Split('.')[0];
            if (Guid.TryParseExact(attempt, "N", out _) && !history.Contains(attempt) && attempt != (key.GetValue("Pending") as string))
                key.DeleteValue(value, false);
        }
        key.Flush();
    }
    internal static bool RollbackCompleted(Guid id)
    {
        using var key = OpenRead(Public);
        return key?.GetValue(id.ToString("N") + ".rolledBack") as int? == 1;
    }

    internal static void CompleteRollback(Guid id)
    {
        Set(Public, id.ToString("N") + ".rolledBack", 1);
        Clear();
    }

    internal static void ClosePending()
    {
        Set(Private, "Permit", null);
        Set(Public, "Pending", null);
        Set(Public, "Current", null);
    }

    internal static void Clear()
    {
        ClosePending();
        Set(Private, "Recovery", null);
    }

    internal static void RemoveState()
    {
        ProductRegistry.Delete(Public);
        ProductRegistry.Delete(Private);
        ServiceDeviceMarker.ClearRegistration();
    }

    internal static void Claim(Guid id)
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Set(Public, id.ToString("N") + ".process", $"{process.Id}/{process.StartTime.ToFileTimeUtc()}");
    }

    internal static bool Expired(Guid id)
    {
        using var key = OpenRead(Public);
        return key?.GetValue(id.ToString("N") + ".until") is long until &&
            !RecoveryRules.MayImport(until, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    internal static ServiceSwitch.Attempt? Reservation()
    {
        if (Current() is not { } id) return null;
        using var key = OpenRead(Public);
        var parts = (key?.GetValue(id.ToString("N") + ".installer") as string)?.Split('/');
        return parts is [var process, var birth] && int.TryParse(process, out var pid) && long.TryParse(birth, out var created)
            ? new(id, pid, created) : null;
    }

    internal static bool MatchesInstaller(Guid id, int pid, long created)
    {
        using var key = OpenRead(Public);
        return key?.GetValue(id.ToString("N") + ".installer") as string == $"{pid}/{created}";
    }

    internal static bool Importing(Guid id)
    {
        using var key = OpenRead(Public);
        if (key?.GetValue(id.ToString("N") + ".process") is not string claim) return false;
        var parts = claim.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var pid) || !long.TryParse(parts[1], out var created)) return false;
        try
        {
            using var process = new ObservedProcess(pid);
            return process.Created == created && !process.HasExited;
        }
        catch (System.ComponentModel.Win32Exception) { return ServiceControl.ProcessId(ServicePaths.ServiceName) == pid; }
    }

    internal static void Grant(Permit permit) => Set(Private, "Permit", JsonSerializer.Serialize(permit));

    internal static Permit Consume(Guid id, HandoverEndpoint endpoint) => Locked(id, () =>
    {
        using var key = ProductRegistry.OpenExisting(Private);
        if (Expired(id) || key?.GetValue("Permit") is not string json || JsonSerializer.Deserialize<Permit>(json) is not { } permit
            || !RecoveryRules.Permit(id, Current(), permit.Transaction, endpoint.Name, permit.Endpoint.Name, endpoint.Pid, permit.Endpoint.Pid, Outcome(id)))
            throw new HandoverException();
        key.DeleteValue("Permit");
        key.Flush();
        return permit;
    });

    // 重新设置的两个登记值要等配置落盘后再改。开机时只完成与磁盘配置相同的那一次。
    private sealed record SetupBinding(string Server, string? Owner, Guid? Device, string SealedSecret, string Client);

    internal static void PrepareSetup(AgentConfig config) => Set(Private, "Configure", JsonSerializer.Serialize(Binding(config)));

    private static SetupBinding Binding(AgentConfig config) =>
        new(config.ServerUrl, config.OwnerSid, config.DeviceId, config.AccessClientSecretProtected, config.AccessClientId);

    internal static void CompleteSetup(bool required = false)
    {
        using var key = OpenRead(Private);
        if (key?.GetValue("Configure") is not string text)
        {
            if (required) throw new IOException("找不到这次设置的记录。");
            return;
        }
        var expected = JsonSerializer.Deserialize<SetupBinding>(text);
        var saved = InstallData.ReadConfig(InstalledService.Command);
        if (saved is not null && Binding(saved) == expected)
        {
            var device = saved.DeviceToken.Length > 0 ? saved.DeviceId : null;
            Set(Public, "Latest", null);
            ServiceDeviceMarker.Publish(device);
            WriteOwner(saved.OwnerSid);
            if (ServiceDeviceMarker.ReadChecked() != device || ReadOwner() != saved.OwnerSid) throw new IOException("没能保存这次设置。");
        }
        else if (required) throw new IOException("没能核对这次设置。");
        Set(Private, "Configure", null);
    }

    internal static string? ReadOwner()
    {
        using var key = OpenRead(Private);
        return key?.GetValue("OwnerSid") as string;
    }

    internal static void WriteOwner(string? sid) => Set(Private, "OwnerSid", sid);

    private static int _ownerUnsafeLogged;

    /// <summary>
    /// 服务里用的归属账户（别的账户登录时要不要先问）：恢复记录那一项被改成别的账户也能修改时，里面写的归属不可信，
    /// 按"归属不明"算（RecoveryRules.UnknownOwner），这样谁登录在电脑前都先问；记一次日志，不让远程请求出错。
    /// </summary>
    internal static string? OwnerForService()
    {
        try { return ReadOwner(); }
        catch (ProductRegistryException ex)
        {
            if (Interlocked.Exchange(ref _ownerUnsafeLogged, 1) == 0) AgentLog.Warn($"读不了归属账户，按归属不明处理（谁登录都先问）：{ex.Message}");
            return RecoveryRules.UnknownOwner;
        }
    }

    private static void Set(ProductKey path, string name, object? value, RegistryValueKind kind = RegistryValueKind.Unknown)
    {
        using var key = OpenWritable(path);
        if (value is null) key.DeleteValue(name, false);
        else key.SetValue(name, value, kind);
        key.Flush();
    }

    // 只在同步写入配置、提交结果或撤回许可时持有。进程退出后内核释放锁，下一次恢复可以继续。
    internal static T Locked<T>(Guid id, Func<T> action)
    {
        using var handle = SafeDirectory.TransactionLock(id);
        return action();
    }
}
