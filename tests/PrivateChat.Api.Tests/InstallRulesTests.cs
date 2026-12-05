using PrivateChat.Agent.Service;
using PrivateChat.Agent;
using PrivateChat.Agent.Telemetry;
using System.Text.Json;
using static PrivateChat.Agent.Service.SafeDirectoryRules;

namespace PrivateChat.Api.Tests;

public sealed class InstallRulesTests
{
    // 2026-11-27 虚拟机第六轮：已有服务上的安装被打断，双击程序答应"恢复"以后什么都没发生
    [Theory]
    [InlineData(true, 5, false, true, true, false, true)]    // 装在已有服务上的交接被打断（结果已经记成 5）：退回
    [InlineData(true, null, false, true, true, false, true)] // 停了服务、还没碰服务登记就被结束（还没有结果）：退回
    [InlineData(true, null, false, false, true, false, true)] // 不填配置串的升级被打断：退回
    [InlineData(true, 5, false, true, false, false, true)]   // 首次运行装成服务没做完：照旧退回到没有服务
    [InlineData(true, null, true, false, false, true, true)] // 卸载已经提交了删除：照旧做完
    [InlineData(true, null, false, false, true, true, false)] // 卸载还没提交删除：不在这里动（重新卸载、安装时会退回）
    [InlineData(true, null, false, false, false, false, false)] // 全新安装、不是交接：不在这里动
    [InlineData(true, 0, false, true, true, false, false)]   // 已经提交了：不在这里动
    [InlineData(false, 5, false, true, true, false, false)]  // 记录里已经是另一笔：不动
    public void Recovering_on_request_rolls_back_an_interrupted_install_over_a_service(bool same, int? outcome, bool deletionPending,
        bool handover, bool hadService, bool uninstall, bool expected) =>
        Assert.Equal(expected, RecoveryRules.RecoverOnRequest(same, outcome, deletionPending, handover, hadService, uninstall));

    [Theory]
    [InlineData(true, false, true, true, "RolledBack")]
    [InlineData(false, false, true, true, "Running")]
    [InlineData(true, false, true, false, "NotRunning")]
    [InlineData(true, true, true, true, "StillPending")]
    [InlineData(true, false, false, false, "None")]
    public void Recovering_on_request_always_says_how_it_went_while_there_is_a_service(bool rolledBack, bool pending, bool registered, bool running, string expected)
    {
        var notice = RecoveryRules.AfterRecoverRequest(rolledBack, pending, registered, running);
        Assert.Equal(expected, notice.ToString());
        Assert.Equal(notice == RecoverNotice.None, RecoveryRules.RecoverText(notice).Length == 0);
    }

    // 复查：--recover-install 以前不管怎样都去启动服务
    [Theory]
    [InlineData(true, true, false, true, false, true)]    // 退回了、装之前在跑：启动
    [InlineData(true, false, false, true, false, false)]  // 退回了、装之前就停着：不启动
    [InlineData(false, false, false, true, false, true)]  // 没退回、没有没做完的：照旧启动
    [InlineData(false, true, false, true, true, false)]   // 禁用的：一律不启动
    [InlineData(true, true, false, true, true, false)]
    [InlineData(true, true, true, true, false, false)]    // 还没恢复完：不启动
    [InlineData(true, true, false, false, false, false)]  // 没有服务了
    public void Recovering_on_request_starts_the_service_only_when_it_should_run(bool rolledBack, bool wasRunning, bool pending,
        bool registered, bool disabled, bool expected) =>
        Assert.Equal(expected, RecoveryRules.StartAfterRecover(rolledBack, wasRunning, pending, registered, disabled));

    [Theory]
    [InlineData(true, false, true, false, false, false, "RolledBackStopped")] // 装之前就停着：照实说，不说"没有运行起来"
    [InlineData(true, false, true, false, true, true, "Disabled")]
    [InlineData(false, false, true, false, true, true, "Disabled")]
    [InlineData(true, false, true, false, true, false, "NotRunning")]       // 本该跑起来的
    [InlineData(false, false, true, false, false, false, "NotRunning")]
    [InlineData(true, false, true, true, false, false, "RolledBack")]       // 在跑就说在跑
    [InlineData(true, true, true, false, false, true, "StillPending")]
    public void Recovering_on_request_says_the_service_is_stopped_or_disabled_on_purpose(bool rolledBack, bool pending, bool registered,
        bool running, bool wasRunning, bool disabled, string expected)
    {
        var notice = RecoveryRules.AfterRecoverRequest(rolledBack, pending, registered, running, wasRunning, disabled);
        Assert.Equal(expected, notice.ToString());
        Assert.NotEmpty(RecoveryRules.RecoverText(notice));
        Assert.DoesNotContain("没有运行起来", RecoveryRules.RecoverText(RecoverNotice.Disabled));
        Assert.DoesNotContain("没有运行起来", RecoveryRules.RecoverText(RecoverNotice.RolledBackStopped));
    }

    /// <summary>拿不到安装锁时分不清是服务自己在退回还是另一个安装窗口开着：不能只说"还有一个窗口开着"。</summary>
    [Fact]
    public void Recovering_on_request_while_something_else_holds_the_lock_says_so_neutrally()
    {
        var text = RecoveryRules.RecoverText(RecoverNotice.Busy);
        Assert.Contains("恢复", text);
        Assert.Contains("过一会儿", text);
        Assert.DoesNotContain("还有一个安装或卸载的窗口开着", text);
    }

    // 复查：服务自己退回时，正在跑的就是新程序，换不掉自己，只放回了设置
    [Theory]
    [InlineData("new", "new", true)]
    [InlineData("new", "old", false)]  // 旧程序真放回去了
    [InlineData(null, "same", false)]  // 这次没换程序
    [InlineData("new", null, false)]   // 查不到现在的程序
    public void Self_rollback_text_says_whether_the_program_was_put_back(string? newImage, string? current, bool staysNew)
    {
        Assert.Equal(staysNew, RecoveryRules.ProgramStaysNew(newImage, current));
        var text = RecoveryRules.SelfRollbackText(staysNew);
        Assert.Equal(staysNew, text.Contains("程序本身已经是新版本"));
        Assert.Contains("设置", text);
    }

    // 复查：以前从目录自己身上取编号再核对，永远对得上，说过"已保留在……"的目录也删了
    [Theory]
    [InlineData(true, false, "A-1", "A-1", true)]   // 当时判定可以删、放了记号
    [InlineData(true, false, null, "A-1", false)]   // 说过"已保留在……"的（没有记号）、以前的版本留下的
    [InlineData(true, false, "B-2", "A-1", false)]  // 记号写的是别的目录
    [InlineData(true, true, "A-1", "A-1", false)]   // 这次刚说过"留在……"的
    [InlineData(false, false, "A-1", "A-1", false)] // 名字不对
    [InlineData(true, false, "A-1", null, false)]
    public void Only_folders_marked_disposable_when_decided_are_swept(bool name, bool kept, string? marker, string? identity, bool expected) =>
        Assert.Equal(expected, QuarantineRules.Sweep(name, kept, marker, identity));

    private static QuarantineRules.Entry E(string? scope, string name, bool directory = false, bool removable = true) => new(scope, name, directory, removable);

    [Fact]
    public void A_data_folder_is_cleared_only_when_every_entry_is_known()
    {
        QuarantineRules.Entry[] known =
        [
            E("", "config.json"), E("", "install.json"), E("logs", "service.log"), E("", "logs", true),
            E("runtime/PrivateChat.Agent", "abcdefABCDEF", true), E("runtime/PrivateChat.Agent/abcdefABCDEF", "x.dll"),
            E(null, "Agent", true), E(null, QuarantineRules.Marker),
        ];
        Assert.True(QuarantineRules.OnlyKnown(known));
        Assert.True(QuarantineRules.OnlyKnown([]));
        // 有一项不认得：一个都不删（以前先删认得的，删到目录才失败）
        Assert.False(QuarantineRules.OnlyKnown([.. known, E("", "notes.txt")]));
        Assert.False(QuarantineRules.OnlyKnown([.. known, E(null, "backup.zip")]));
        Assert.False(QuarantineRules.OnlyKnown([.. known, E(null, "Other", true)]));
        Assert.False(QuarantineRules.OnlyKnown([.. known, E("", QuarantineRules.Marker)])); // 记号只认最上面那层
        Assert.False(QuarantineRules.OnlyKnown([.. known, E(null, QuarantineRules.Marker, directory: true)]));
        // 名字认得、但类型、所有者、权限或链接不对
        Assert.False(QuarantineRules.OnlyKnown([.. known, E("", "logs")]));
        Assert.False(QuarantineRules.OnlyKnown([.. known, E("", "config.json", directory: true)]));
        Assert.False(QuarantineRules.OnlyKnown([E("", "config.json", removable: false)]));
        Assert.False(QuarantineRules.OnlyKnown([E(null, "Agent", true, removable: false)]));
    }

    [Theory]
    [InlineData(true, false, "下次安装时会再试着删掉")]
    [InlineData(true, true, "下次安装时会再试着删掉")]
    [InlineData(false, false, "已保留在")]
    [InlineData(false, true, "保留在")]
    public void A_folder_left_behind_says_whether_it_will_be_deleted_later(bool marked, bool rollback, string expected)
    {
        var text = QuarantineRules.KeptText(@"C:\ProgramData\PrivateChat.x.untrusted", marked, rollback);
        Assert.Contains(expected, text);
        Assert.Contains(@"C:\ProgramData\PrivateChat.x.untrusted", text);
        if (!marked) Assert.DoesNotContain("删掉", text);
    }

    [Theory]
    [InlineData(5, true, true)]
    [InlineData(5, false, false)]  // 安装程序还在：由它退回
    [InlineData(8, true, true)]
    [InlineData(null, true, false)] // 交接成了
    [InlineData(0, true, false)]
    public void Service_rolls_back_itself_only_when_the_installer_is_gone(int? exit, bool gone, bool expected) =>
        Assert.Equal(expected, RecoveryRules.RecoverAfterHandover(exit, gone));

    [Theory]
    [InlineData("PrivateChat.019f87140a2b4c1d8e3f5a6b7c8d9e0f.untrusted", true)]
    [InlineData("privatechat.019F87140A2B4C1D8E3F5A6B7C8D9E0F.UNTRUSTED", true)]
    [InlineData("PrivateChat.019f87140a2b4c1d8e3f5a6b7c8d9e0f.new", false)]
    [InlineData("PrivateChat.019f87140a2b4c1d8e3f5a6b7c8d9e0f.restore", false)]
    [InlineData("PrivateChat", false)]
    [InlineData("PrivateChat.notaguid000000000000000000000000.untrusted", false)]
    [InlineData("PrivateChat.019f87140a2b4c1d8e3f5a6b7c8d9e0.untrusted", false)]
    [InlineData("PrivateChat.x.019f87140a2b4c1d8e3f5a6b7c8d9e0f.untrusted", false)]
    [InlineData("Other.019f87140a2b4c1d8e3f5a6b7c8d9e0f.untrusted", false)]
    public void Only_our_quarantined_data_folders_are_swept(string name, bool expected) =>
        Assert.Equal(expected, RecoveryRules.QuarantineName(name, "PrivateChat"));

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("active", null, true)]
    [InlineData("active", 0, false)]
    [InlineData("active", 5, true)]
    public void Pending_waits_for_rollback_but_yields_to_durable_commit(string? id, int? result, bool pending) =>
        Assert.Equal(pending, RecoveryRules.Pending(id, result));

    [Theory]
    [InlineData("old", "old", "new", "backup", true, true, "VerifyCurrent")]
    [InlineData("backup", "old", "new", "backup", false, true, "VerifyCurrent")]
    [InlineData("new", "old", "new", "backup", true, true, "RestoreBackup")]
    [InlineData(null, "old", "new", "backup", true, true, "RestoreBackup")]
    [InlineData("foreign", "old", "new", "backup", true, true, "Reject")]
    [InlineData("new", null, "new", null, false, false, "RemoveNew")]
    [InlineData(null, null, "new", null, false, false, "Missing")]
    [InlineData("new", "old", "new", "backup", false, true, "Reject")]
    public void Rollback_identifies_the_installed_image(string? current, string? original, string? staged, string? copy,
        bool backup, bool hadExe, string action) =>
        Assert.Equal(action, RecoveryRules.Image(current, original, staged, copy, backup, hadExe).ToString());

    [Fact]
    public void Runtime_environment_replaces_only_the_target_variable()
    {
        var merged = RecoveryRules.Environment(["PRIVATECHAT_AGENT_AUTOUPDATE=off", "dotnet_bundle_extract_base_dir=old", "OTHER=a=b"],
            new Dictionary<string, string> { ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = "new" });
        Assert.Equal(["PRIVATECHAT_AGENT_AUTOUPDATE=off", "OTHER=a=b", "DOTNET_BUNDLE_EXTRACT_BASE_DIR=new"], merged);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Updater_can_swap_only_with_its_own_readiness_handle(bool created, bool denied)
    {
        using var handle = new MemoryStream();
        int restarts = 0, errors = 0;
        bool recorded = false;
        var ready = UpdateReadiness.Open(() => denied ? throw new UnauthorizedAccessException() : (handle, created),
            () => recorded = true, () => { Assert.True(recorded); restarts++; }, _ => errors++);
        Assert.Equal(created, ready == handle);
        Assert.Equal(created ? 0 : 1, restarts);
        Assert.Equal(restarts, errors);
        Assert.Equal(created || denied, handle.CanRead);
    }

    private const string User = "S-1-5-21-1-2-3-1001";
    private const string CreatorOwner = "S-1-3-0";
    private static readonly DirectoryAce Admin = Allow(Admins);
    private static readonly DirectoryAce Sys = Allow(SafeDirectoryRules.System);

    private static DirectoryAce Allow(string sid) => new(sid, PlainAllow: true, FullControl: true, InheritsToChildren: true);

    [Theory]
    [InlineData(Admins, false, true, "Ok")]
    [InlineData(SafeDirectoryRules.System, false, true, "Ok")]
    [InlineData(TrustedInstaller, false, true, "Ok")]
    [InlineData(TrustedInstaller, false, false, "MoveAside")]
    [InlineData(Admins, true, true, "MoveAside")]
    [InlineData(SafeDirectoryRules.System, true, false, "MoveAside")]
    [InlineData(User, false, true, "MoveAside")]
    [InlineData(User, false, false, "MoveAside")]
    [InlineData(CreatorOwner, false, true, "MoveAside")]
    [InlineData(null, false, true, "MoveAside")]
    public void Owner_link_and_protection_determine_verdict(string? owner, bool link, bool protect, string expected)
        => Assert.Equal(expected, Verdict(owner, link, protect, [Sys, Admin]).ToString());

    [Fact]
    public void Protected_acl_must_contain_exactly_two_inheritable_full_control_allows()
    {
        DirectoryAce[][] repair =
        [
            [], [Admin], [Sys, Sys], [Admin, Admin], [Sys, Admin, Allow(User)], [Sys, Admin, Allow(CreatorOwner)],
            [Sys, Allow(CreatorOwner)], [Sys, Admin with { PlainAllow = false }], [Sys, Admin with { FullControl = false }],
            [Sys, Admin with { InheritsToChildren = false }], [Sys, default],
        ];
        foreach (var acl in repair)
            Assert.Equal(DirectoryVerdict.MoveAside, Verdict(Admins, false, true, acl));
        Assert.Equal(DirectoryVerdict.Ok, Verdict(Admins, false, true, [Admin, Sys]));
    }

    [Theory]
    [InlineData(null, true, true, false)]
    [InlineData("somewhere else", true, true, false)]
    [InlineData("previous --service --extra", true, true, false)]
    [InlineData("PREVIOUS --service", true, true, true)]
    [InlineData("previous --service", false, true, false)]
    [InlineData("previous --service", true, false, false)]
    public void Carry_requires_independent_registration_and_both_directory_handles(string? image, bool root, bool agent, bool carry)
        => Assert.Equal(carry, PreviousInstall(image, "previous --service",
            root ? DirectoryVerdict.Ok : DirectoryVerdict.MoveAside, agent ? DirectoryVerdict.Ok : DirectoryVerdict.MoveAside));

    [Theory]
    [InlineData("config.json", true)]
    [InlineData("install.json", true)]
    [InlineData("update-failed.json", true)]
    [InlineData("pending-update-status.json", true)]
    [InlineData("telemetry.json", false)]
    [InlineData("connection-log.json", false)]
    [InlineData("runtime", false)]
    [InlineData("logs", false)]
    [InlineData("config.json.tmp", false)]
    [InlineData("../config.json", false)]
    public void Only_durable_records_are_carried(string name, bool expected)
        => Assert.Equal(expected, CarryFile(name, true, 1, Admins, [new(Admins, false, -1), new(SafeDirectoryRules.System, false, -1)]));

    [Theory]
    [InlineData(0x2)]
    [InlineData(0x4)]
    [InlineData(0x10)]
    [InlineData(0x40)]
    [InlineData(0x100)]
    [InlineData(0x10000)]
    [InlineData(0x40000)]
    [InlineData(0x80000)]
    [InlineData(0x40000000)]
    [InlineData(0x10000000)]
    public void Write_grants_to_other_sids_disqualify_files(int mask)
    {
        Assert.False(CarryFile("config.json", true, 1, Admins, [new(User, false, mask)]));
        Assert.False(CarryFile("config.json", true, 1, Admins, [new(CreatorOwner, false, mask)]));
        Assert.True(CarryFile("config.json", true, 1, Admins, [new(User, true, mask), new(User, false, 0x120089)]));
    }

    [Fact]
    public void Personal_owners_multiple_links_special_files_and_unknown_or_null_acl_fail_closed()
    {
        Assert.False(CarryFile("config.json", true, 1, User, []));
        Assert.False(CarryFile("config.json", true, 2, Admins, []));
        Assert.False(CarryFile("config.json", false, 1, Admins, []));
        Assert.False(CarryFile("config.json", true, 1, Admins, null));
        Assert.False(CarryFile("config.json", true, 1, Admins, [default]));
    }

    [Fact]
    public void Program_files_allow_helper_reads_and_windows_inheritance()
    {
        FileAce[] installed = [new(Admins, false, -1), new(TrustedInstaller, false, -1),
            new(CreatorOwner, false, -1, InheritOnly: true), new("S-1-5-32-545", false, 0x1200a9)];
        Assert.True(ProgramAccess(Admins, installed));
        Assert.False(ProgramAccess(User, installed));
        Assert.False(ProgramAccess(Admins, [.. installed, new(User, false, 2)]));
        Assert.False(ProgramAccess(Admins, [new(CreatorOwner, false, -1)]));
        Assert.False(ProgramAccess(Admins, null));
    }

    [Theory]
    [InlineData("null", null)]
    [InlineData("-1", null)]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("3", 3)]
    [InlineData("4", null)]
    [InlineData("4294967295", null)]
    [InlineData("\"3\"", null)]
    public void Saved_policy_is_null_or_a_valid_value(string json, int? expected)
    {
        Assert.Equal(expected, InstallRecord.Read("{\"sasOriginal\":" + json + "}").Original);
        Assert.Equal(expected, InstallRecord.Read(InstallRecord.Write(expected, "0.8.13")).Original);
    }

    [Theory]
    [InlineData("{\"sasOriginal\":null}", true)]
    [InlineData("{\"sasOriginal\":0}", true)]
    [InlineData("{\"sasOriginal\":4}", false)]
    [InlineData("{\"sasOriginal\":null,\"sasKnown\":false}", false)]
    public void Unknown_policy_is_distinct_from_an_absent_value(string json, bool known)
    {
        var record = InstallRecord.Read(json);
        Assert.Equal(known, record.SasKnown);
        Assert.Equal(known, InstallRecord.Read(InstallRecord.Write(record.Original, "1", known)).SasKnown);
    }

    [Theory]
    [InlineData(true, false, "old", "Original")]
    [InlineData(true, true, "old", "BuildFresh")]
    [InlineData(true, true, "stranger", "BuildFresh")]
    [InlineData(true, true, null, "BuildFresh")]
    [InlineData(true, true, "stage", "RewritePublished")]
    [InlineData(true, true, "repair", "RewritePublished")]
    [InlineData(false, true, "stage", "RemovePublished")]
    [InlineData(false, true, "stranger", "LeaveAlone")]
    public void Rollback_uses_only_the_recorded_tree(bool registered, bool parked, string? current, string expected)
        => Assert.Equal(expected, RecoveryRules.Tree(registered, parked, current, "old", "stage", "repair").ToString());

    [Theory]
    [InlineData(true, true, true, false, 0, false)]
    [InlineData(false, false, false, false, null, false)]
    [InlineData(false, false, true, true, null, false)]
    [InlineData(false, false, true, false, null, true)]
    [InlineData(false, true, false, true, 5, true)]
    [InlineData(false, false, true, true, 0, true)]
    [InlineData(false, false, true, false, 5, false)]
    public void Boot_while_installer_holds_lock_needs_a_verified_ready_tree(bool blocked, bool restored,
        bool published, bool special, int? outcome, bool expected) =>
        Assert.Equal(expected, RecoveryRules.CanBoot(blocked, restored, published, special, outcome));

    [Fact]
    public void Service_requires_a_matching_unconsumed_permit_for_this_transaction()
    {
        var id = Guid.NewGuid();
        Assert.True(RecoveryRules.Permit(id, id, id, "pipe", "pipe", 10, 10, null));
        Assert.False(RecoveryRules.Permit(id, null, id, "pipe", "pipe", 10, 10, null));
        Assert.False(RecoveryRules.Permit(id, id, Guid.NewGuid(), "pipe", "pipe", 10, 10, null));
        Assert.False(RecoveryRules.Permit(id, id, id, "other", "pipe", 10, 10, null));
        Assert.False(RecoveryRules.Permit(id, id, id, "pipe", "pipe", 10, 11, null));
        Assert.False(RecoveryRules.Permit(id, id, id, "pipe", "pipe", 10, 10, 0));
        Assert.False(RecoveryRules.Permit(id, id, id, "pipe", "pipe", 10, 10, 5));
    }

    [Theory]
    [InlineData("--apply-update", true, true)]
    [InlineData("--session-worker", true, false)]
    [InlineData("--session-worker", false, true)]
    [InlineData("--probe-hardware", false, true)]
    [InlineData("--install", false, false)]
    [InlineData(null, false, false)]
    public void Stop_waits_only_for_installed_system_children(string? mode, bool updaterOnly, bool busy)
    {
        Assert.Equal(busy, InstallProcessRules.Busy("S-1-5-18", () => mode, updaterOnly));
        Assert.False(InstallProcessRules.Busy("S-1-5-21-1-2-3-1001", () => throw new InvalidOperationException(), updaterOnly));
    }

    [Fact]
    public void Missing_or_damaged_optional_record_does_not_refuse_other_records()
    {
        Assert.Throws<IOException>(() => InstallCarry.Optional(() => throw new IOException(), FailedUpdate.Parse));
        Assert.False(InstallCarry.RejectedRecord(new System.ComponentModel.Win32Exception(32)));
        Assert.True(InstallCarry.RejectedRecord(new System.ComponentModel.Win32Exception(2)));
        Assert.Equal((null, true), InstallCarry.Optional(() => null, FailedUpdate.Parse));
        Assert.Equal((null, false), InstallCarry.Optional(() => "{}", FailedUpdate.Parse));
        Assert.Equal((null, false), InstallCarry.Optional(() => throw new InvalidDataException(), PendingUpdateStatus.Parse));
        var valid = InstallCarry.Optional(() => """{"version":"1.2.3","at":"2026-01-01T00:00:00Z"}""", FailedUpdate.Parse);
        Assert.True(valid.Valid);
        Assert.Equal("1.2.3", valid.Value!.Version);
    }

    [Fact]
    public void Rewriting_config_keeps_encrypted_fields_and_drops_old_plaintext_and_unknown_fields()
    {
        var config = AgentConfig.Parse("""{"ServerUrl":"https://example.invalid","DeviceTokenProtected":"AQID","DeviceToken":"old","other":true}""");
        using var fresh = new MemoryStream();
        config.Save(fresh);
        fresh.Position = 0;
        using var doc = JsonDocument.Parse(fresh);
        var written = doc.RootElement;
        Assert.Equal("AQID", written.GetProperty("DeviceTokenProtected").GetString());
        Assert.True(config.HasServer);
        Assert.False(written.TryGetProperty("DeviceToken", out _));
        Assert.False(written.TryGetProperty("other", out _));
        Assert.Throws<JsonException>(() => AgentConfig.Parse("null"));
    }

    [Fact]
    public void Update_records_round_trip_only_the_product_fields()
    {
        var failure = FailedUpdate.Parse("""{"version":"0.8.13-beta","at":"2026-01-01T00:00:00Z","unknown":1}""");
        Assert.Equal(failure, FailedUpdate.Parse(JsonSerializer.Serialize(failure)));
        Assert.DoesNotContain("unknown", JsonSerializer.Serialize(failure));
        var device = Guid.NewGuid();
        var pending = new PendingUpdateStatus(device, new string('F', 64),
            new(Guid.NewGuid(), DateTimeOffset.UtcNow, "manual", "0.8.13", null, "up-to-date", 1, null, null));
        Assert.Equal(pending, PendingUpdateStatus.Parse(JsonSerializer.Serialize(pending)));
        Assert.Throws<JsonException>(() => PendingUpdateStatus.Parse(JsonSerializer.Serialize(pending with { OriginHash = "bad" })));
        Assert.Throws<JsonException>(() => FailedUpdate.Parse("{}"));
        Assert.Throws<JsonException>(() => InstallRecord.Read("{}"));
    }

    [Theory]
    [InlineData("", "logs", true, true)]
    [InlineData("", "stranger", false, false)]
    [InlineData("", "telemetry-probe-123.json", true, false)]
    [InlineData("", "telemetry-probe-123.json.tmp", true, false)]
    [InlineData("", "telemetry-probe-x.json.tmp", false, false)]
    [InlineData("", "connection-log.json", true, false)]
    [InlineData("", "connection-log.json.tmp", true, false)]
    [InlineData("", "connection-log.json.bak", false, false)]
    [InlineData("logs", "worker-123.log.old", true, false)]
    [InlineData("logs", "other.log", false, false)]
    [InlineData("runtime", "PrivateChat.Agent", true, true)]
    [InlineData("runtime", "other", false, false)]
    [InlineData("runtime/PrivateChat.Agent", "01234567ab-_", true, true)]
    [InlineData("runtime/PrivateChat.Agent", "1a2b", true, true)]
    [InlineData("runtime/PrivateChat.Agent", "unrelated", false, false)]
    [InlineData("update", "PrivateChat.Agent-0.8.13.exe.part", true, false)]
    [InlineData("update", "PrivateChat.Agent-0.8.13.exe.part.json", true, false)]
    [InlineData("update", "PrivateChat.Agent-0.8.13.exe.json", false, false)]
    public void Uninstall_only_descends_through_product_names(string scope, string name, bool expected, bool folder)
    {
        Assert.Equal(expected, InstallFiles.Known(scope, name, out var directory));
        Assert.Equal(folder, directory);
    }

    [Theory]
    [InlineData(InstallerExit.Ok, 0, "操作已完成")]
    [InlineData(99, 99, "操作没有完成")]
    [InlineData(InstallerExit.Failed, 1, "操作没有完成")]
    [InlineData(InstallerExit.Usage, 2, "命令参数不对")]
    [InlineData(InstallerExit.Signature, 3, "发布签名不对，没有安装")]
    [InlineData(InstallerExit.Cancelled, 4, "已取消")]
    [InlineData(InstallerExit.HandoverFailed, 5, "没能把设置交给系统服务")]
    [InlineData(InstallerExit.ServiceStartFailed, 6, "系统服务没能启动")]
    [InlineData(InstallerExit.NotElevated, 7, "要管理员同意才能继续")]
    [InlineData(InstallerExit.OtherDevice, 8, "系统服务已经添加为另一台设备")]
    [InlineData(InstallerExit.DirectoryUntrusted, 9, "数据文件夹被占用或无法安全打开，请稍后再试")]
    public void Exit_codes_and_messages_are_stable(int code, int expected, string message)
    {
        Assert.Equal(expected, code);
        Assert.Equal(message, InstallerExit.Message(code));
    }
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("foreign", null, false)]
    [InlineData("stage", null, false)]
    [InlineData("original", null, true)]
    [InlineData("original", "restored", false)]
    [InlineData("restored", "restored", true)]
    public void Boot_checks_the_exact_rollback_directory(string? current, string? restored, bool expected) =>
        Assert.Equal(expected, RecoveryRules.RestoredTree(current, "original", restored));
    [Theory]
    [InlineData(99, true)]
    [InlineData(100, false)]
    [InlineData(101, false)]
    public void A_delayed_importer_cannot_commit_after_the_sender_can_resume(long now, bool expected) =>
        Assert.Equal(expected, RecoveryRules.MayImport(100, now));
    private const string Users = RegistryKeyRules.Users;
    private const int KeyAll = RegistryKeyRules.KeyAll, KeyRead = RegistryKeyRules.KeyRead;

    // HKLM\SOFTWARE 下新建一项默认继承来的权限（虚拟机上 2026-11-27 读到的那一份）：
    // O:BA D:AI(A;CIID;KR;;;BU)(A;CIID;KA;;;BA)(A;CIID;KA;;;SY)(A;CIIOID;KA;;;CO)(A;CIID;KR;;;AC)(A;CIID;KR;;;S-1-15-3-1024-…)
    private static readonly FileAce[] InheritedSoftwareAcl =
    [
        new(Users, false, KeyRead), new(Admins, false, KeyAll), new(SafeDirectoryRules.System, false, KeyAll),
        new(CreatorOwner, false, 0x10000000, InheritOnly: true), new("S-1-15-2-1", false, KeyRead),
        new("S-1-15-3-1024-1065365936-1281604716-3511738428-1654721687-432734479-3232135806-4053264122-3456934681", false, KeyRead),
    ];

    private static readonly FileAce[] ProtectedPublic = [new(SafeDirectoryRules.System, false, KeyAll), new(Admins, false, KeyAll), new(Users, false, KeyRead)];
    private static readonly FileAce[] ProtectedPrivate = [new(SafeDirectoryRules.System, false, KeyAll), new(Admins, false, KeyAll)];

    [Fact]
    public void The_default_inherited_software_acl_is_repaired_not_rejected()
    {
        // 普通用户建不了、改不了它（只有只对子项生效的 CREATOR OWNER 和只读的 ACE）：改成本来的那一份，不当成被人动过
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, InheritedSoftwareAcl, isProtected: false, usersRead: true));
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, InheritedSoftwareAcl, isProtected: false, usersRead: false));
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(SafeDirectoryRules.System, InheritedSoftwareAcl, isProtected: false, usersRead: true));
    }

    [Fact]
    public void The_protected_acl_the_installer_sets_is_accepted_unchanged()
    {
        Assert.Equal(KeyVerdict.Ok, RegistryKeyRules.Judge(Admins, ProtectedPublic, isProtected: true, usersRead: true));
        Assert.Equal(KeyVerdict.Ok, RegistryKeyRules.Judge(Admins, ProtectedPrivate, isProtected: true, usersRead: false));
        Assert.Equal(KeyVerdict.Ok, RegistryKeyRules.Judge(TrustedInstaller, ProtectedPublic, isProtected: true, usersRead: true));
    }

    [Fact]
    public void Anything_short_of_the_intended_protected_acl_is_repaired()
    {
        // 恢复记录那一项不能让 Users 读：先改好再写
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, ProtectedPublic, isProtected: true, usersRead: false));
        // 公开的项少了 Users 只读、没受保护、多一条拒绝、多一条应用容器只读、管理员不是全权
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, ProtectedPrivate, isProtected: true, usersRead: true));
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, ProtectedPublic, isProtected: false, usersRead: true));
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, [.. ProtectedPublic, new(User, true, KeyAll)], isProtected: true, usersRead: true));
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, [.. ProtectedPublic, new("S-1-15-2-1", false, KeyRead)], isProtected: true, usersRead: true));
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins,
            [new(SafeDirectoryRules.System, false, KeyAll), new(Admins, false, KeyRead), new(Users, false, KeyRead)], isProtected: true, usersRead: true));
        // 没有 SYSTEM 那一条：服务自己都写不了，也要改
        Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, [new(Admins, false, KeyAll), new(Users, false, KeyRead)], isProtected: true, usersRead: true));
    }

    [Theory]
    [InlineData(Users, 0x20019 | 0x2)]        // Users 能写值
    [InlineData(Users, 0x20019 | 0x4)]        // 能建子项
    [InlineData(User, 0x10000)]               // 某个用户能删
    [InlineData(User, 0x40000)]               // 能改权限
    [InlineData(User, 0x80000)]               // 能改所有者
    [InlineData("S-1-1-0", 0x40000000)]       // Everyone：GENERIC_WRITE
    [InlineData("S-1-5-11", 0x10000000)]      // 已验证的用户：GENERIC_ALL
    [InlineData("S-1-15-2-1", 0xF003F)]       // 应用容器全权
    public void A_write_right_for_anyone_else_is_rejected(string sid, int mask)
    {
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(Admins, [.. ProtectedPublic, new(sid, false, mask)], isProtected: true, usersRead: true));
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(Admins, [.. InheritedSoftwareAcl, new(sid, false, mask)], isProtected: false, usersRead: true));
        // 只对子项生效的也算：我们自己建的子项都带着自己的权限，但别的子项会继承它
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(Admins, [.. ProtectedPublic, new(sid, false, mask, InheritOnly: true)], isProtected: true, usersRead: true));
    }

    [Fact]
    public void A_foreign_owner_or_an_unreadable_ace_is_rejected()
    {
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(User, ProtectedPublic, isProtected: true, usersRead: true));
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(null, ProtectedPublic, isProtected: true, usersRead: true));
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(Users, InheritedSoftwareAcl, isProtected: false, usersRead: true));
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(Admins, [.. ProtectedPublic, default], isProtected: true, usersRead: true));
        // CREATOR OWNER 只有只对子项生效时才不算
        Assert.Equal(KeyVerdict.Reject, RegistryKeyRules.Judge(Admins, [.. ProtectedPublic, new(CreatorOwner, false, KeyAll)], isProtected: true, usersRead: true));
    }

    [Fact]
    public void Read_only_rights_for_others_never_reject()
    {
        // KEY_READ、GENERIC_READ、GENERIC_EXECUTE、SYNCHRONIZE 都只是读
        foreach (var mask in new[] { KeyRead, unchecked((int)0x80000000), 0x20000000, 0x00100000 | KeyRead, 0x1 })
            Assert.Equal(KeyVerdict.Repair, RegistryKeyRules.Judge(Admins, [.. ProtectedPrivate, new(User, false, mask)], isProtected: true, usersRead: false));
    }

    [Fact]
    public void An_unreadable_owner_record_counts_as_unknown_and_asks_everyone()
    {
        Assert.True(SwitchDecision.AskBeforeActive(RecoveryRules.UnknownOwner, "S-1-5-21-1-2-3-1001"));
        Assert.False(SwitchDecision.AskBeforeActive(RecoveryRules.UnknownOwner, null));
    }
}
