using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PrivateChat.Agent;
using PrivateChat.Agent.Service;

namespace PrivateChat.Api.Tests;

public sealed class AgentHandoverTests
{
    private static readonly Guid Device = Guid.NewGuid();
    private const string Sid = "S-1-5-21-1-2-3-1001";
    [Fact]
    public void Preview_contains_only_the_displayed_device_and_canonical_destination()
    {
        var request = (Adopt with { DeviceName = "家里的电脑" }).Validate();
        var preview = HandoverPreview.From(request);
        Assert.Equal(new HandoverPreview("adopt", "https://example.invalid/path", Device, "家里的电脑"), preview.Validate());
        Assert.NotEqual(preview, HandoverPreview.From(request with { DeviceId = Guid.NewGuid() }));
        Assert.Throws<HandoverException>(() => (preview with { DeviceName = "bad\nname" }).Validate());
    }

    [Fact]
    public void Cleanup_proof_binds_requester_transaction_kind_device_and_server_path()
    {
        var id = Guid.NewGuid();
        var proof = new TransferProof(id, Device, "adopt", "https://EXAMPLE.invalid:443/path/", Sid);
        Assert.False(SwitchRules.Terminal(0, proof, false));
        Assert.True(SwitchRules.Terminal(0, proof with { Accepted = true }, false));
        Assert.False(SwitchRules.Terminal(5, proof, true));
        Assert.True(SwitchRules.Terminal(5, proof, false));
        Assert.True(SwitchRules.Terminal(10, proof, true));
        Assert.False(proof.PermitsCleanup);
        Assert.True((proof with { Accepted = true }).PermitsCleanup);
        Assert.True((proof with { Kind = "setup" }).PermitsCleanup);
        Assert.True(proof.Covers(id, Device, "adopt", "https://example.invalid/path", Sid));
        Assert.False(proof.Covers(Guid.NewGuid(), Device, "adopt", proof.ServerUrl, Sid));
        Assert.False(proof.Covers(id, null, "setup", proof.ServerUrl, Sid));
        Assert.False(proof.Covers(id, Device, "adopt", "https://example.invalid/Path", Sid));
        Assert.False(proof.Covers(id, Device, "adopt", proof.ServerUrl, "other"));
    }

    private static HandoverPayload Setup => new(1, "setup", "https://example.invalid/path/", "client", "secret", null, null, Sid);
    private static string Token(string fields) => Convert.ToBase64String(Encoding.ASCII.GetBytes(fields)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".signature";
    private static HandoverPayload Adopt => Setup with { Kind = "adopt", DeviceId = Device, DeviceToken = Token($"{Device:N}.{Guid.NewGuid():N}.123") };

    [Theory]
    [InlineData("v", "0")]
    [InlineData("v", "2")]
    [InlineData("v", "null")]
    [InlineData("kind", "\"move\"")]
    [InlineData("kind", "\"adopt\"")]
    [InlineData("serverUrl", "\"file:///tmp\"")]
    [InlineData("serverUrl", "\"/relative\"")]
    [InlineData("serverUrl", "null")]
    [InlineData("serverUrl", "\"https://u:p@example.invalid/\"")]
    [InlineData("serverUrl", "\"https://example.invalid/?secret=x\"")]
    [InlineData("serverUrl", "\"https://example.invalid/#x\"")]
    [InlineData("serverUrl", "\"https://example.invalid/\\n\"")]
    [InlineData("accessClientId", "\"client\\r\\nfoo\"")]
    [InlineData("accessClientSecret", "\"secret\\u0000\"")]
    [InlineData("accessClientId", "null")]
    [InlineData("accessClientSecret", "null")]
    [InlineData("ownerSid", "\"S-1-5-18\"")]
    [InlineData("ownerSid", "\"S-1-5-21-1-2-3-123\\u0000\"")]
    [InlineData("ownerSid", "\"S-1-5-21-1-2-3-x\"")]
    [InlineData("ownerSid", "\"S-1-5-21-1-2-3-999999999999\"")]
    [InlineData("deviceToken", "\"secret\"")]
    [InlineData("deviceId", "\"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\"")]
    public void Invalid_payload_is_a_handover_failure(string field, string value)
    {
        var json = JsonSerializer.SerializeToNode(Setup, JsonSerializerOptions.Web)!;
        json[field] = JsonNode.Parse(value);
        Assert.Equal(InstallerExit.HandoverFailed, Assert.Throws<HandoverException>(() => HandoverPayload.Parse(json)).Code);
    }

    [Fact]
    public void Round_trip_limits_and_redaction()
    {
        foreach (var p in new[] { Setup, Adopt })
        {
            var valid = p with { AccessClientSecret = new string('é', 512), RequesterSid = null };
            Assert.Equal(valid with { ServerUrl = "https://example.invalid/path" },
                HandoverPayload.Parse(JsonSerializer.SerializeToNode(valid, JsonSerializerOptions.Web)));
            Assert.Throws<HandoverException>(() => (valid with { AccessClientSecret = valid.AccessClientSecret + "a" }).Validate());
            Assert.DoesNotContain(p.AccessClientSecret, p.ToString());
            if (p.DeviceToken is { } token) Assert.DoesNotContain(token, p.ToString());
        }
        var boundary = Adopt;
        var token4k = boundary.DeviceToken!.PadRight(4096, 'A');
        (boundary with { DeviceToken = token4k }).Validate();
        Assert.Throws<HandoverException>(() => (boundary with { DeviceToken = token4k + "A" }).Validate());
        Assert.Throws<HandoverException>(() => (boundary with { DeviceId = Guid.NewGuid() }).Validate());
        Assert.Throws<HandoverException>(() => (boundary with { DeviceId = null }).Validate());
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("A.sig")]
    [InlineData("$$$.sig")]
    [InlineData("eA.")]
    [InlineData("extra.dot.sig")]
    [InlineData(null)]
    public void Invalid_token_envelope(string? token) =>
        Assert.Throws<HandoverException>(() => (Adopt with { DeviceToken = token }).Validate());

    [Theory]
    [InlineData("x", "1")]
    [InlineData("00000000000000000000000000000001", "x")]
    [InlineData("00000000000000000000000000000001", "1.extra")]
    public void Invalid_token_fields(string user, string unix) =>
        Assert.Throws<HandoverException>(() => (Adopt with { DeviceToken = Token($"{Device:N}.{user}.{unix}") }).Validate());

    [Theory]
    [InlineData(null, null, 0, 0)]
    [InlineData(null, 0, 254, 0)]
    [InlineData(0, 5, 0, 5)]
    [InlineData(5, 0, 0, 5)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(null, 0, 1, 0)]
    [InlineData(null, null, 4, 4)]
    [InlineData(null, null, 254, 5)]
    [InlineData(null, null, null, 5)]
    [InlineData(null, 5, 10, 10)]
    [InlineData(10, 5, 10, 10)]
    public void Only_this_attempt_decides(int? receipt, int? outcome, int? exit, int expected) =>
        Assert.Equal(expected, SwitchRules.FinalCode(receipt, outcome, exit));

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(true, false, false, true, false)]
    public void Only_an_unconfirmed_sender_can_resume(bool stopped, bool rejected, bool rolledBack, bool accepted, bool resume)
    {
        var proof = new TransferProof(Guid.NewGuid(), Device, "adopt", Adopt.ServerUrl, Sid, Accepted: accepted, Rejected: rejected);
        Assert.Equal(resume, proof.PermitsResume(stopped, rolledBack));
    }

    [Fact]
    public void Older_end_records_and_live_additions_keep_the_newest_ids_in_order()
    {
        var ids = Enumerable.Range(0, 140).Select(_ => Guid.NewGuid()).ToArray();
        var config = AgentConfig.Parse(System.Text.Json.JsonSerializer.Serialize(new AgentConfig { PendingEnds = [.. ids[..138]] }));
        config.RememberEnd(ids[138]);
        config.RememberEnd(ids[139]);
        Assert.Equal(ids[11..139], config.PendingEnds);
        Assert.Equal(ids[139], config.RetiredSession);
        Assert.DoesNotContain(ids[0], config.PendingEnds!);
    }

    [Theory]
    [InlineData("HTTPS://User:Secret@Example.Invalid/private?token=x", "https://example.invalid:443")]
    [InlineData("http://[::1]:8000/a", "http://[::1]:8000")]
    [InlineData("relative", "")]
    public void Display_contains_only_the_origin(string url, string expected) => Assert.Equal(expected, AgentConfig.DisplayServer(url));

    [Fact]
    public void Approval_uses_effective_server_and_detects_new_replacement()
    {
        var paired = new AgentConfig { ServerUrl = "http://old.invalid/path", DeviceId = Device, DeviceTokenProtected = "old" };
        var same = HandoverApproval.Describe(paired, Adopt, true);
        Assert.Equal(new HandoverApproval("http://old.invalid:80/path", false, PairingEffect.Keeps), same);
        var fresh = HandoverApproval.Describe(null, Setup, false);
        Assert.Equal(PairingEffect.None, fresh.Effect);
        var replacement = HandoverApproval.Describe(paired, Setup, true);
        Assert.Equal(new HandoverApproval("https://example.invalid:443/path", true, PairingEffect.Replaces), replacement);
        Assert.False(fresh.Covers(replacement));
        Assert.True(replacement.Covers(fresh));
        Assert.False(replacement.Covers(same));
        var unreadable = HandoverApproval.Describe(null, Setup, true);
        Assert.Equal(new HandoverApproval("https://example.invalid:443/path", true, PairingEffect.Unknown), unreadable);
        Assert.True(unreadable.Covers(replacement));
        Assert.False(replacement.Covers(unreadable));
    }

    // 2026-11-27 虚拟机第六轮：已经配好对的服务上再装一次（同一个服务器的配置串），窗口说"尚未配对""会替换原来的配对"，其实配对留着
    [Fact]
    public void Same_server_setup_over_a_paired_service_says_the_pairing_is_kept()
    {
        var paired = new AgentConfig { ServerUrl = "https://example.invalid/path", DeviceId = Device, DeviceTokenProtected = "sealed" };
        var preview = HandoverPreview.From(Setup);
        var approval = HandoverApproval.Describe(paired, preview, registered: true);
        // 许可照旧要"替换"（Merge 会换掉 Access 凭据），说给人听的是实际结果
        Assert.True(approval.Replace);
        Assert.Equal(PairingEffect.Keeps, approval.Effect);
        Assert.Equal(Device.ToString(), approval.DeviceText(paired, preview));
        var text = approval.PairingText(paired);
        Assert.Contains("已经设置过", text);
        Assert.Contains("原来的配对保留", text);
        Assert.Contains("https://example.invalid:443/path", text);
        Assert.DoesNotContain("替换", text);
        Assert.DoesNotContain("连接凭据", text);
        Assert.Contains("连接凭据会换成", approval.PairingText(new AgentConfig
            { ServerUrl = paired.ServerUrl, DeviceId = Device, DeviceTokenProtected = "sealed", AccessClientId = "old" }));
        // 文字和服务实际做的是同一个条件
        var merged = ImportRules.Merge(paired, Setup, Protect, approval.Replace);
        Assert.Equal(Device, merged.DeviceId);
        Assert.Equal("sealed", merged.DeviceTokenProtected);
    }

    [Theory]
    [InlineData("http://other.invalid", true, "Replaces", "尚未配对", "替换")]
    [InlineData(null, true, "Unknown", "尚未配对", "如果这台电脑已经配对")]
    [InlineData(null, false, "None", "尚未配对", "")]
    [InlineData("unpaired", true, "None", "尚未配对", "")]
    public void Pairing_text_follows_what_the_install_does(string? server, bool registered, string effect, string device, string phrase)
    {
        AgentConfig? previous = server switch
        {
            null => null,
            "unpaired" => new AgentConfig { ServerUrl = "https://example.invalid/path" },
            _ => new AgentConfig { ServerUrl = server, DeviceId = Device, DeviceTokenProtected = "sealed" },
        };
        var preview = HandoverPreview.From(Setup);
        var approval = HandoverApproval.Describe(previous, preview, registered);
        Assert.Equal(effect, approval.Effect.ToString());
        Assert.Equal(device, approval.DeviceText(previous, preview));
        var text = approval.PairingText(previous);
        if (phrase.Length == 0) Assert.Equal("", text); else Assert.Contains(phrase, text);
        Assert.DoesNotContain("保留", text);
        if (previous is { DeviceTokenProtected.Length: > 0 })
            Assert.Null(ImportRules.Merge(previous, Setup, Protect, approval.Replace).DeviceId); // 真的换掉了
    }

    [Fact]
    public void Adopting_another_device_shows_the_handed_over_device_and_warns()
    {
        var paired = new AgentConfig { ServerUrl = "https://example.invalid/path", DeviceId = Guid.NewGuid(), DeviceTokenProtected = "sealed" };
        var preview = HandoverPreview.From(Adopt);
        var approval = HandoverApproval.Describe(paired, preview, registered: true);
        Assert.Equal(PairingEffect.Replaces, approval.Effect);
        Assert.Equal(Device.ToString(), approval.DeviceText(paired, preview));
        Assert.Contains("替换", approval.PairingText(paired));
    }

    [Fact]
    public void Approval_that_said_kept_does_not_cover_a_replacement()
    {
        var paired = new AgentConfig { ServerUrl = "https://example.invalid/path", DeviceId = Device, DeviceTokenProtected = "sealed" };
        var kept = HandoverApproval.Describe(paired, Setup, true);
        var moved = HandoverApproval.Describe(new AgentConfig { ServerUrl = "http://other.invalid", DeviceId = Device, DeviceTokenProtected = "sealed" }, Setup, true);
        Assert.Equal(kept.Address, moved.Address);
        Assert.False(kept.Covers(moved));
        Assert.False(kept.Covers(HandoverApproval.Describe(null, Setup, true)));
        Assert.True(kept.Covers(kept));
    }

    [Fact]
    public void Upgrade_without_a_setup_string_says_the_pairing_is_kept_only_when_paired()
    {
        var paired = new AgentConfig { ServerUrl = "https://example.invalid/path", DeviceId = Device, DeviceTokenProtected = "sealed" };
        Assert.Contains("原来的配对保留", HandoverApproval.UpgradeText(paired, registered: true));
        Assert.Equal("", HandoverApproval.UpgradeText(paired, registered: false));
        Assert.Equal("", HandoverApproval.UpgradeText(new AgentConfig { ServerUrl = paired.ServerUrl }, registered: true));
        Assert.Equal("", HandoverApproval.UpgradeText(null, registered: true));
    }

    /// <summary>2026-11-28 虚拟机第七轮：升级完、配对留着，安装窗口最后还说"如果托盘显示设备码，请到网页上输入"。</summary>
    [Fact]
    public void Install_window_last_line_only_mentions_a_device_code_when_a_new_pairing_is_expected()
    {
        var paired = new AgentConfig { ServerUrl = "https://example.invalid/path", DeviceId = Device, DeviceTokenProtected = "sealed" };
        // 不填配置串：装着服务、带过去的设置里有配对才算留着
        Assert.True(HandoverApproval.KeptAfterInstall(paired, registered: true, setup: null));
        Assert.False(HandoverApproval.KeptAfterInstall(paired, registered: false, setup: null));
        Assert.False(HandoverApproval.KeptAfterInstall(null, registered: true, setup: null)); // 旧设置的来源无法确认
        Assert.False(HandoverApproval.KeptAfterInstall(new AgentConfig { ServerUrl = paired.ServerUrl }, registered: true, setup: null));
        // 填了配置串：和窗口里"配对保留"是同一个条件，也和 Merge 真做的一致
        Assert.True(HandoverApproval.KeptAfterInstall(paired, registered: true, Setup));
        Assert.Equal(Device, ImportRules.Merge(paired, Setup, Protect, HandoverApproval.Describe(paired, Setup, true).Replace).DeviceId);
        var moved = new AgentConfig { ServerUrl = "http://other.invalid", DeviceId = Device, DeviceTokenProtected = "sealed" };
        Assert.False(HandoverApproval.KeptAfterInstall(moved, registered: true, Setup));
        Assert.Null(ImportRules.Merge(moved, Setup, Protect, replace: true).DeviceId);
        Assert.Equal(HandoverApproval.KeptAfterInstall(paired, true, Setup), HandoverApproval.Describe(paired, Setup, true).Effect == PairingEffect.Keeps);
        // 说的话
        Assert.DoesNotContain("设备码，请到网页上输入", HandoverApproval.DoneText(true));
        Assert.Contains("不用重新输设备码", HandoverApproval.DoneText(true));
        Assert.Contains("如果托盘显示设备码，请到网页上输入", HandoverApproval.DoneText(false));
        Assert.All(new[] { HandoverApproval.DoneText(true), HandoverApproval.DoneText(false) }, text => Assert.EndsWith("这个窗口可以关了。", text));
    }

    /// <summary>2026-11-28 虚拟机第七轮：托盘切换的确认窗口只写了设备编号，没说配对留着、这个账户里那一份会关掉。</summary>
    [Fact]
    public void Switch_from_the_tray_says_the_pairing_is_kept_and_the_account_copy_is_replaced()
    {
        var preview = HandoverPreview.From(Adopt);
        // 没有服务（托盘里只有这时才有这一项）：装完就是交过来的这一台
        var fresh = HandoverApproval.Describe(null, preview, registered: false);
        Assert.Equal(PairingEffect.None, fresh.Effect);
        Assert.Equal(Device.ToString(), fresh.DeviceText(null, preview));
        var text = fresh.HandoverText(preview);
        Assert.Contains("配对保留", text);
        Assert.Contains("不用重新输设备码", text);
        Assert.Contains("会被关掉，换成系统服务接着运行", text);
        Assert.Equal(Device, ImportRules.Merge(new AgentConfig(), Adopt, Protect).DeviceId); // 真的是这一台
        // 服务原来有别的配对：前面已经说会替换，不再说"保留"，只说那一份会关掉
        var other = new AgentConfig { ServerUrl = "https://example.invalid/path", DeviceId = Guid.NewGuid(), DeviceTokenProtected = "sealed" };
        var replacing = HandoverApproval.Describe(other, preview, registered: true);
        Assert.DoesNotContain("保留", replacing.HandoverText(preview));
        Assert.Contains("会被关掉", replacing.HandoverText(preview));
        Assert.DoesNotContain("保留", HandoverApproval.Describe(null, preview, registered: true).HandoverText(preview));
        // 配置串装的（命令行、首次运行）：没有这句
        Assert.Equal("", HandoverApproval.Describe(null, HandoverPreview.From(Setup), registered: false).HandoverText(HandoverPreview.From(Setup)));
    }

    [Fact]
    public void New_server_uses_requesting_owner()
    {
        var old = new AgentConfig { ServerUrl = "https://old.invalid", OwnerSid = "S-1-5-21-4-5-6-1002" };
        Assert.Equal(Sid, ImportRules.Merge(old, Setup, Protect, true).OwnerSid);
        Assert.Equal("S-1-12-1-1-2-3-4", (Setup with { RequesterSid = "S-1-12-1-1-2-3-4" }).Validate().RequesterSid);
    }

    [Fact]
    public void Header_address_and_serialized_config_have_limits()
    {
        (Setup with { AccessClientId = new string('a', 512) }).Validate();
        Assert.Throws<HandoverException>(() => (Setup with { AccessClientId = new string('a', 513) }).Validate());
        Assert.Throws<HandoverException>(() => (Setup with { ServerUrl = Setup.ServerUrl + new string('a', 2048) }).Validate());
        Assert.Throws<HandoverException>(() => ImportRules.Merge(new(), Setup, _ => new string('A', 65536)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Setup_updates_access_and_only_keeps_pairing_on_same_server(bool same)
    {
        var ended = Guid.NewGuid();
        var existing = new AgentConfig { ServerUrl = same ? Setup.ServerUrl.TrimEnd('/') : "http://other.invalid",
            DeviceId = Device, DeviceTokenProtected = "sealed", RetiredSession = ended };
        Assert.True(ImportRules.Replaces(existing, Setup.Validate()));
        var config = ImportRules.Merge(existing, Setup, Protect, replace: true);
        Assert.Equal(Setup.ServerUrl.TrimEnd('/'), config.ServerUrl);
        Assert.Equal(same ? Device : null, config.DeviceId);
        Assert.Equal(same ? "sealed" : "", config.DeviceTokenProtected);
        Assert.Equal(same ? ended : (Guid?)null, config.RetiredSession);
        Assert.Equal("protected-secret", config.AccessClientSecretProtected);
        Assert.Equal("client", config.AccessClientId);
        Assert.Equal(same ? null : Sid, config.OwnerSid);
        Assert.Equal("sealed", existing.DeviceTokenProtected);
    }

    [Fact]
    public void Same_device_is_already_saved_even_on_a_different_server()
    {
        var existing = new AgentConfig { ServerUrl = "https://old.invalid", DeviceId = Device, DeviceTokenProtected = "old",
            AccessClientId = "old-client", AccessClientSecretProtected = "old-secret", OwnerSid = "old-owner" };
        var payload = Adopt;
        Assert.True(ImportRules.AlreadySaved(existing, payload));
        Assert.False(ImportRules.Replaces(existing, payload));
        Assert.Same(existing, ImportRules.Merge(existing, payload, _ => throw new InvalidOperationException(), true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("S-1-5-21-4-5-6-1002")]
    public void Same_device_with_a_retiring_session_keeps_the_protected_owner(string? owner)
    {
        var retained = new AgentConfig { DeviceId = Device, DeviceTokenProtected = "sealed", OwnerSid = "old-json" };
        var old = Guid.NewGuid();
        var retired = Guid.NewGuid();
        var transaction = Guid.NewGuid();
        var payload = Adopt with { PendingEnds = [old], RetiringSession = retired };
        var saved = ImportRules.RecordAdoption(retained, ImportRules.Merge(retained, payload, Protect), payload, transaction, owner);
        Assert.Equal(owner, saved.OwnerSid);
        Assert.Equal(transaction, saved.Adoption);
        Assert.Equal("sealed", saved.DeviceTokenProtected);
        Assert.True(saved.MustEnd(old));
        Assert.True(saved.MustEnd(retired));
        Assert.Equal("old-json", retained.OwnerSid);
    }

    [Fact]
    public void Fresh_adoption_and_confirmed_replacement_save_the_supplied_pairing()
    {
        var payload = Adopt;
        var existing = new AgentConfig { DeviceId = Guid.NewGuid(), DeviceTokenProtected = "old" };
        Assert.True(ImportRules.Replaces(existing, payload));
        Assert.Equal(8, Assert.Throws<HandoverException>(() => ImportRules.Merge(existing, payload, Protect)).Code);
        foreach (var config in new[] { ImportRules.Merge(new(), payload, Protect), ImportRules.Merge(existing, payload, Protect, true) })
        {
            Assert.Equal(Device, config.DeviceId);
            Assert.Equal("protected-" + payload.DeviceToken, config.DeviceTokenProtected);
            Assert.Equal(Sid, config.OwnerSid);
        }
    }

    [Theory]
    [InlineData(0, true, "设置已保存")]
    [InlineData(1, false, "操作没有完成")]
    [InlineData(2, false, "命令参数不对")]
    [InlineData(3, false, "发布签名不对，没有安装")]
    [InlineData(4, false, "已取消")]
    [InlineData(5, false, "没能把设置交给系统服务")]
    [InlineData(6, false, "系统服务没能启动")]
    [InlineData(7, false, "要管理员同意才能继续")]
    [InlineData(8, false, "系统服务已经添加为另一台设备")]
    [InlineData(9, false, "数据文件夹被占用或无法安全打开，请稍后再试")]
    [InlineData(10, false, "上次安装还没有恢复完成，请重新运行安装或卸载程序")]
    public void Receipt_messages(int code, bool committed, string message)
    {
        var result = HandoverResult.FromCode(code);
        Assert.Equal(code, result.Code);
        Assert.Equal(committed, result.Committed);
        Assert.Equal(message, result.Message);
    }

    private static string Protect(string value) => value.Length == 0 ? "" : "protected-" + value;
}
