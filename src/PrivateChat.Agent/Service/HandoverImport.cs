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
        Process? installer = null;
        if (dev is null)
        {
            var args = ServiceHost.StartArguments;
            if (args.Length == 0)
            {
                var journal = InstallTransaction.Read();
                return journal is not null && !RecoveryRules.CanBoot(journal.Handover, journal.ReadyToResume, InstallTransaction.Outcome(journal.Id))
                    ? InstallerExit.HandoverFailed : null;
            }
            if (args is not ["--transaction", var transaction, "--handover-pipe", var name, "--handover-pid", var pid]
                || !Guid.TryParseExact(transaction, "N", out id) || HandoverEndpoint.Parse(name, pid) is not { } requested)
                return InstallerExit.HandoverFailed;
            endpoint = requested;
            try
            {
                if (InstallTransaction.Current() != id) throw new HandoverException();
                permit = InstallTransaction.Consume(id, endpoint);
                InstallTransaction.Claim(id);
                installer = Process.GetProcessById(endpoint.Pid);
                _ = installer.Handle;
                if (installer.StartTime.ToFileTimeUtc() != permit.InstallerCreated || installer.HasExited) throw new HandoverException();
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
            HandoverPayload payload;
            try
            {
#if DEBUG
                if (dev?.Fixture == true)
                {
                    var nonce = await Console.In.ReadLineAsync(limit.Token);
                    await channel.SendAsync(new JsonObject { ["cmd"] = "fixture", ["nonce"] = nonce }, limit.Token);
                }
#endif
                payload = await HandoverPipe.RequestAsync(channel, TimeSpan.FromSeconds(30), limit.Token);
#if DEBUG
                if (development && SessionWorker.TestSeamsAllowed()
                    && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") is { } failure && failure is "after-payload" or "stuck")
                {
                    if (failure == "after-payload" && ServiceDeviceMarker.TestDirectory is { } stateDir) File.Delete(Path.Combine(stateDir, "installed"));
                    throw new HandoverException();
                }
#endif
                result = development ? Save() : InstallTransaction.Locked(id, Save);
            }
            catch (Exception ex)
            {
                var code = ex is HandoverException error ? error.Code : InstallerExit.HandoverFailed;
                RecordFailure(code);
                result = HandoverResult.FromCode(code);
            }
#if DEBUG
            if (development && result.Committed && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") == "after-save-no-result") return null;
#endif
            await HandoverPipe.SendResultAsync(channel, result, CancellationToken.None);
#if DEBUG
            if (dev?.Fixture == true && result.Committed)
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
                existing.OwnerSid = priorOwner ?? existing.OwnerSid;
                var config = ImportRules.Merge(existing, payload, Dpapi.Protect, permit?.Replace == true);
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
                    limit.Token.ThrowIfCancellationRequested();
                    if (installer?.HasExited == true) throw new HandoverException();
                    if (development) WriteTestOutcome(0); else InstallTransaction.Finish(id, 0);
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

        void RecordFailure(int code)
        {
            if (development) WriteTestOutcome(code); else Fail(id, code);
        }

        void WriteTestOutcome(int code)
        {
#if DEBUG
            if (ServiceDeviceMarker.TestDirectory is { } test)
            {
                var outcome = Path.Combine(test, id.ToString("N") + ".outcome");
                File.WriteAllText(outcome + ".tmp", code.ToString());
                File.Move(outcome + ".tmp", outcome, true);
            }
#endif
        }
    }

    private static void Fail(Guid id, int code) => InstallTransaction.Locked(id, () =>
    {
        if (InstallTransaction.Outcome(id) is null) InstallTransaction.Finish(id, code);
        return code;
    });
}
