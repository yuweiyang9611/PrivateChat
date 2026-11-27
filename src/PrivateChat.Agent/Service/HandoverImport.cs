using System.Diagnostics;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

internal static class HandoverImport
{
    internal static async Task<int?> BeforeStartAsync(AgentServiceHost.DevOptions? dev, string dir, CancellationToken ct)
    {
        var endpoint = dev?.Handover;
        Guid id = default;
        InstallTransaction.Permit? permit = null;
        ObservedProcess? installer = null;
        if (dev is null)
        {
            var args = ServiceHost.StartArguments;
            if (args.Length == 0)
            {
                return Installer.RecoverForBoot();
            }
            if (args is not ["--transaction", var transaction, "--handover-pipe", var name, "--handover-pid", var pid]
                || !Guid.TryParseExact(transaction, "N", out id) || HandoverEndpoint.Parse(name, pid) is not { } requested)
                return InstallerExit.HandoverFailed;
            endpoint = requested;
            try
            {
                if (InstallTransaction.Read() is not { } journal || journal.Id != id || !journal.PublishedForStart ||
                    journal.StageIdentity is null || SafeDirectory.Identity(ServicePaths.Root) != journal.StageIdentity ||
                    InstallTransaction.Current() != id) throw new HandoverException();
                permit = InstallTransaction.Consume(id, endpoint);
                InstallTransaction.Claim(id);
                installer = new ObservedProcess(endpoint.Pid);
                if (installer.Created != permit.InstallerCreated || installer.HasExited) throw new HandoverException();
            }
            catch (Exception)
            {
                installer?.Dispose();
                if (permit is not null) Fail(id, InstallerExit.HandoverFailed);
                return InstallerExit.HandoverFailed;
            }
        }
#if DEBUG
        else if (ServiceDeviceMarker.TestDirectory is { } state)
        {
            Directory.CreateDirectory(state);
            if (endpoint is not null) File.WriteAllText(Path.Combine(state, "pending"), endpoint.Name);
            File.WriteAllText(Path.Combine(state, "installed"), Environment.ProcessId.ToString());
            if (endpoint is not null) id = Guid.ParseExact(endpoint.Name[HandoverEndpoint.Prefix.Length..], "N");
        }
#endif
        if (endpoint is null) return null;
        using var process = installer;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var development = dev is not null;
        var publish = ServiceDeviceMarker.Publisher(development) ?? throw new HandoverException();
        var path = Path.Combine(dir, "config.json");
        var staged = Path.Combine(dir, "config.json.tmp");
        HandoverResult result;
        try
        {
            await using var channel = await endpoint.ConnectAsync(limit.Token);
            HandoverPayload? received = null;
            HandoverPayload payload;
            try
            {
#if DEBUG
                if (SessionWorker.TestSeamsAllowed() && dev?.Fixture == true)
                {
                    var nonce = await Console.In.ReadLineAsync(limit.Token);
                    await channel.SendAsync(new JsonObject { ["cmd"] = "fixture", ["nonce"] = nonce }, limit.Token);
                }
                var preview = SessionWorker.TestSeamsAllowed() && development && dev?.Fixture != true ? await HandoverPipe.PreviewAsync(channel, limit.Token) : null;
                if (preview is not null && SessionWorker.TestSeamsAllowed() &&
                    Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_PREVIEW") is { } approve)
                {
                    File.WriteAllText(Path.Combine(dir, "preview.json"), System.Text.Json.JsonSerializer.Serialize(preview));
                    while (!File.Exists(approve)) await Task.Delay(50, limit.Token);
                }
#endif
                payload = await HandoverPipe.RequestAsync(channel, TimeSpan.FromSeconds(30), limit.Token);
#if DEBUG
                if (preview is not null && preview != HandoverPreview.From(payload)) throw new HandoverException();
                if (development && SessionWorker.TestSeamsAllowed() &&
                    Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_HOLD") is { } release)
                {
                    File.WriteAllText(Path.Combine(dir, "payload-received"), "1");
                    while (!File.Exists(release)) await Task.Delay(50, limit.Token);
                }
                if (development && SessionWorker.TestSeamsAllowed()
                    && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") is { } failure && failure is "after-payload" or "stuck")
                {
                    if (failure == "after-payload" && ServiceDeviceMarker.TestDirectory is { } stateDir) File.Delete(Path.Combine(stateDir, "installed"));
                    throw new HandoverException();
                }
                if (SessionWorker.TestSeamsAllowed() && development && dev?.Fixture != true)
                {
                    using var requester = System.Security.Principal.WindowsIdentity.GetCurrent();
                    payload = payload with { RequesterSid = requester.User!.Value };
                }
#endif
                received = payload;
                result = development ? Save() : InstallTransaction.Locked(id, Save);
            }
            catch (Exception ex)
            {
                var code = ex is HandoverException error ? error.Code : InstallerExit.HandoverFailed;
                RecordFailure(code, received);
                result = HandoverResult.FromCode(code);
            }
#if DEBUG
            if (SessionWorker.TestSeamsAllowed() && development && result.Committed && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") == "after-save-no-result") return null;
#endif
            await HandoverPipe.SendResultAsync(channel, result, CancellationToken.None);
#if DEBUG
            if (development && SessionWorker.TestSeamsAllowed() && result.Committed &&
                Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") == "stop-before-connect") return InstallerExit.Ok;
            if (SessionWorker.TestSeamsAllowed() && dev?.Fixture == true && result.Committed)
            {
                // 测试端在正常启动有机会补写设备编号之前检查磁盘。
                if ((await channel.ReceiveAsync(limit.Token))?["cmd"]?.GetValue<string>() != "checked") return InstallerExit.HandoverFailed;
            }
#endif
            return result.Committed || (development && result.Code == InstallerExit.OtherDevice) ? null : result.Code;

            HandoverResult Save()
            {
                limit.Token.ThrowIfCancellationRequested();
                if (!development && (installer!.HasExited || InstallTransaction.Outcome(id) is not null)) throw new HandoverException();
                var existing = File.Exists(path) ? AgentConfig.Parse(File.ReadAllText(path)) : new AgentConfig();
                var priorOwner = development ? existing.OwnerSid : InstallTransaction.ReadOwner();
                existing.OwnerSid = priorOwner;
                var replace = permit?.Replace == true;
#if DEBUG
                if (SessionWorker.TestSeamsAllowed() && dev?.Fixture == true && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") == "after-publish") replace = true;
#endif
                if (ImportRules.AlreadySaved(existing, payload) && !ImportRules.SameServer(existing.ServerUrl, payload.ServerUrl))
                    throw new HandoverException(InstallerExit.OtherDevice);
                if (ImportRules.AlreadySaved(existing, payload) && !SwitchDecision.CredentialMatches(existing, payload))
                    throw new HandoverException(InstallerExit.UnreadablePairing);
                var config = ImportRules.Merge(existing, payload, Dpapi.Protect, replace);
                if (payload.Kind == "adopt") config = ImportRules.RecordAdoption(existing, config, payload, id, priorOwner);
                var device = config.DeviceTokenProtected.Length == 0 ? null : config.DeviceId;
                var oldMarker = development ? existing.DeviceId : ServiceDeviceMarker.Read();
                bool replaced = false, hadConfig = File.Exists(path);
                try
                {
                    if (!ReferenceEquals(existing, config))
                    {
                        using (var stream = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            config.Save(stream);
                            stream.Flush(true);
                        }
                        SafeDirectory.Replace(staged, path);
                        replaced = true;
                        publish(device);
                        if (!development) InstallTransaction.WriteOwner(config.OwnerSid);
#if DEBUG
                        if (development && SessionWorker.TestSeamsAllowed() && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") == "after-publish")
                            throw new HandoverException();
#endif
                    }
                    var persisted = AgentConfig.Parse(File.ReadAllText(path));
                    if (!ImportRules.SameServer(persisted.ServerUrl, config.ServerUrl) || persisted.DeviceId != config.DeviceId
                        || persisted.AccessClientId != config.AccessClientId || persisted.AccessClientSecretProtected != config.AccessClientSecretProtected
                        || persisted.DeviceTokenProtected != config.DeviceTokenProtected || (replaced && persisted.OwnerSid != config.OwnerSid))
                        throw new HandoverException();
                    if (payload.Kind == "adopt" && !SwitchDecision.CredentialMatches(persisted, payload))
                        throw new HandoverException(InstallerExit.UnreadablePairing);
                    if (!replaced) publish(device);
                    if (!development && (ServiceDeviceMarker.ReadChecked() != device || InstallTransaction.ReadOwner() != config.OwnerSid))
                        throw new HandoverException();
                    limit.Token.ThrowIfCancellationRequested();
                    if (installer?.HasExited == true || !development && InstallTransaction.Expired(id)) throw new HandoverException();
                    if (development) WriteTestOutcome(0, payload); else InstallTransaction.Finish(id, 0, payload);
                    if (payload.Kind == "adopt")
                    {
                        Telemetry.HardwareTelemetry.ProbeSoon();
                    }
                    return HandoverResult.FromCode(0, device) with { Message = "设置已保存" };
                }
                catch
                {
                    if (!development && InstallTransaction.Outcome(id) == 0) return HandoverResult.FromCode(0, device);
                    if (replaced)
                    {
                        if (hadConfig) existing.Save(dir); else File.Delete(path);
                        publish(oldMarker);
                        if (!development) InstallTransaction.WriteOwner(priorOwner);
                    }
                    throw;
                }
                finally { if (File.Exists(staged)) File.Delete(staged); }
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"服务交接中断（{ex.GetType().Name}）");
            if (!development && InstallTransaction.Outcome(id) == 0) return null;
            RecordFailure(InstallerExit.HandoverFailed);
            return InstallerExit.HandoverFailed;
        }

        void RecordFailure(int code, HandoverPayload? payload = null)
        {
            if (development) WriteTestOutcome(code, payload); else Fail(id, code, payload);
        }

        void WriteTestOutcome(int code, HandoverPayload? payload = null)
        {
#if DEBUG
            if (ServiceDeviceMarker.TestDirectory is { } test)
            {
                var outcome = Path.Combine(test, id.ToString("N") + ".outcome");
                if (payload?.RequesterSid is { } requester)
                    File.WriteAllText(Path.ChangeExtension(outcome, ".proof"), System.Text.Json.JsonSerializer.Serialize(
                        new TransferProof(id, payload.DeviceId, payload.Kind, payload.ServerUrl, requester)));
                File.WriteAllText(outcome + ".tmp", code.ToString());
                File.WriteAllText(Path.Combine(test, "latest"), id.ToString("N"));
                File.Move(outcome + ".tmp", outcome, true);
                File.Delete(Path.Combine(test, "pending"));
            }
#endif
        }
    }

    internal static bool RecordConnection(AgentConfig config, ServerInfo server, AgentServiceHost.DevOptions? dev, bool accepted)
    {
        if (config.Adoption is not { } id || config.DeviceId is not { } device ||
            !HandoverPayload.MatchesDevice(server.DeviceToken, device) || !ImportRules.SameServer(config.ServerUrl, server.Url) ||
            config.DeviceToken != server.DeviceToken || config.AccessClientId != server.AccessClientId ||
            config.AccessClientSecret != server.AccessClientSecret) return false;
        var proof = ServiceSwitch.Proof(id, currentOnly: false);
        if (proof is not { Kind: "adopt", Accepted: false, Rejected: false } || proof.Transaction != id || proof.DeviceId != device ||
            !ImportRules.SameServer(proof.ServerUrl, server.Url) || ServiceSwitch.Outcome(id) != InstallerExit.Ok) return false;
#if DEBUG
        if (dev is not null && ServiceDeviceMarker.TestDirectory is { } dir)
        {
            var file = Path.Combine(dir, id.ToString("N") + ".proof");
            File.WriteAllText(file + ".tmp", System.Text.Json.JsonSerializer.Serialize(proof with { Accepted = accepted, Rejected = !accepted }));
            File.Move(file + ".tmp", file, true);
            return true;
        }
#endif
        if (dev is not null) return false;
        using var self = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!self.IsSystem) return false;
        try { InstallTransaction.RecordAuthentication(proof, accepted); }
        catch (ProductRegistryException ex)
        {
            AgentLog.Warn($"没能记下交接后服务器的答复：{ex.Message}");
            return false;
        }
        return true;
    }

    private static void Fail(Guid id, int code, HandoverPayload? payload = null) => InstallTransaction.Locked(id, () =>
    {
        if (InstallTransaction.Outcome(id) is null) InstallTransaction.Finish(id, code, payload);
        return code;
    });
}
