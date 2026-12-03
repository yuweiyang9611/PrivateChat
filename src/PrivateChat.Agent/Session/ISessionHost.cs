using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

/// <summary>
/// 一次远程会话在哪儿跑：普通模式下就在 Agent 进程里（<see cref="SessionRunner"/>）；
/// 装成系统服务后在服务起的 SYSTEM 工作进程里（服务这边是个代理，转发开始、结束、结束原因）。
/// </summary>
public interface ISessionHost : IAsyncDisposable
{
    Guid Id { get; }
    AgentSessionRequest Request { get; set; }

    /// <summary>会话自己结束了（服务端关闭、连不上、工作进程没了），值是原因。</summary>
    Task<string> Finished { get; }

    void Start();
}

/// <summary>支持安全桌面的会话宿主。重连时暂停授权，收到新的上限时收紧当前会话。</summary>
internal interface ISecureDesktopAuthorityHost : ISessionHost
{
    void SetAuthority(long generation, bool suspended);
    Task RestrictAsync(SecureDesktopGrant limit);
}
