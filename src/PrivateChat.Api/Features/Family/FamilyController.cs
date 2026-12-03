using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Auth;

namespace PrivateChat.Api.Features.Family;

public sealed record MemberDto(Guid Id, string Email, string Username, string DisplayName, UserRole Role, bool ElderMode, Guid? AvatarBlobId, DateTimeOffset CreatedAt, bool Disabled);
public sealed record CreateInviteRequest(string Email, UserRole Role = UserRole.Member, int ExpiresInDays = 30);
public sealed record InviteDto(Guid Id, string? Email, UserRole Role, DateTimeOffset? ExpiresAt, Guid? UsedBy);
public sealed record PatchMemberRequest(string? DisplayName, UserRole? Role, bool? ElderMode, bool? Disabled);

[ApiController]
[Route("api/family")]
[Authorize]
public sealed class FamilyController(FamilyService family) : ControllerBase
{
    [HttpGet("members")]
    public async Task<ActionResult<List<MemberDto>>> Members(CancellationToken ct)
        => await family.MembersAsync(ct);

    [HttpGet("invites")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public async Task<ActionResult<List<InviteDto>>> Invites(CancellationToken ct)
        => await family.InvitesAsync(ct);

    [HttpPost("invites")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public async Task<ActionResult<InviteDto>> CreateInvite([FromBody] CreateInviteRequest req, CancellationToken ct)
        => await family.CreateInviteAsync(User.UserId(), req, ct);

    [HttpDelete("invites/{id:guid}")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public async Task<IActionResult> RevokeInvite(Guid id, CancellationToken ct)
    {
        await family.RevokeInviteAsync(id, ct);
        return NoContent();
    }

    [HttpPatch("members/{id:guid}")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public async Task<ActionResult<MemberDto>> PatchMember(Guid id, [FromBody] PatchMemberRequest req, CancellationToken ct)
        => await family.PatchMemberAsync(User.UserId(), id, req, ct);
}
