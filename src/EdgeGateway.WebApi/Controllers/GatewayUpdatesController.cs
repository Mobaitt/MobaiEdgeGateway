// 业务说明：本控制器负责网关升级任务领取、版本发布和执行状态回报接口。
using System.Text.RegularExpressions;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Domain.Gateways;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Contracts.Gateway;
using EdgeGateway.WebApi.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace EdgeGateway.WebApi.Controllers;

/// <summary>
/// 本控制器负责网关升级任务领取、版本发布和执行状态回报接口。
/// </summary>
[ApiController]
[Route("api/gateway-management/updates")]
[Produces("application/json")]
public sealed class GatewayUpdatesController(
    IManagedGatewayRepository gatewayRepository,
    IGatewayUpdateRepository updateRepository,
    GatewayAgentTokenValidator tokenValidator,
    IOptions<GatewayManagementOptions> options) : ControllerBase
{
    private static readonly Regex ImageReferencePattern =
        new("^[a-z0-9][a-z0-9.:/_-]*@sha256:[a-f0-9]{64}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 获取当前网关待执行的升级任务清单。
    /// </summary>
    [HttpGet]
    [Authorize(Policy = GatewayPermissions.SystemAdmin)]
    public async Task<IActionResult> GetAssignments(CancellationToken cancellationToken)
    {
        var assignments = await updateRepository.GetAssignmentsAsync(cancellationToken).ConfigureAwait(false);
        var response = assignments.Select(assignment => new GatewayUpdateAssignmentResponse(
            assignment.GatewayId,
            assignment.ReleaseId,
            assignment.Release.Version,
            assignment.Release.ImageReference,
            assignment.Status,
            assignment.StatusMessage,
            DateTime.SpecifyKind(assignment.UpdatedAt, DateTimeKind.Utc))).ToArray();
        return Ok(ApiResponse<IReadOnlyList<GatewayUpdateAssignmentResponse>>.Ok(response));
    }

    /// <summary>
    /// 登记新的升级发布版本及其签名清单，供网关后续领取。
    /// </summary>
    [HttpPost("releases")]
    [Authorize(Policy = GatewayPermissions.SystemAdmin)]
    public async Task<IActionResult> CreateRelease(
        [FromBody] CreateGatewayUpdateReleaseRequest request,
        CancellationToken cancellationToken)
    {
        var management = options.Value;
        if (string.IsNullOrWhiteSpace(management.ReleaseSigningPrivateKeyPem))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                ApiResponse.Fail("Remote release signing is not configured on this coordinator."));

        var imageReference = request.ImageReference.Trim();
        if (!ImageReferencePattern.IsMatch(imageReference))
            return BadRequest(ApiResponse.Fail("ImageReference must be a lowercase OCI image reference pinned to a sha256 digest."));

        var gatewayIds = request.GatewayIds.Select(id => id?.Trim() ?? string.Empty).ToArray();
        if (gatewayIds.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128 || id.Any(char.IsControl)) ||
            gatewayIds.Distinct(StringComparer.Ordinal).Count() != gatewayIds.Length)
            return BadRequest(ApiResponse.Fail("Gateway IDs must be unique, non-empty IDs of at most 128 characters."));

        var registeredIds = (await gatewayRepository.GetAllAsync(cancellationToken).ConfigureAwait(false))
            .Select(gateway => gateway.GatewayId)
            .ToHashSet(StringComparer.Ordinal);
        var unknownIds = gatewayIds.Where(id => !registeredIds.Contains(id)).ToArray();
        if (unknownIds.Length > 0)
            return BadRequest(ApiResponse.Fail($"Unknown gateway IDs: {string.Join(", ", unknownIds)}"));
        var tokenlessIds = gatewayIds.Where(id => !management.AgentTokens.ContainsKey(id)).ToArray();
        if (tokenlessIds.Length > 0)
            return BadRequest(ApiResponse.Fail($"Gateway agent tokens are not configured for: {string.Join(", ", tokenlessIds)}"));

        var releaseId = Guid.NewGuid().ToString("N");
        var issuedAt = DateTimeOffset.UtcNow;
        var digestSeparator = imageReference.LastIndexOf('@');
        var digest = imageReference[(digestSeparator + 1)..];
        var releaseNotes = request.ReleaseNotes?.Trim() ?? string.Empty;
        var release = new GatewayUpdateRelease
        {
            ReleaseId = releaseId,
            Version = request.Version.Trim(),
            ImageReference = imageReference,
            Digest = digest,
            ReleaseNotes = releaseNotes,
            CreatedAt = issuedAt.UtcDateTime
        };

        var assignments = new List<GatewayUpdateAssignment>(gatewayIds.Length);
        foreach (var gatewayId in gatewayIds)
        {
            var payload = new GatewayUpdateManifestPayload(
                "1",
                management.ReleaseSigningKeyId,
                gatewayId,
                releaseId,
                release.Version,
                release.ImageReference,
                release.Digest,
                issuedAt,
                release.ReleaseNotes);
            var signed = GatewayUpdateManifestSigner.Sign(payload, management.ReleaseSigningPrivateKeyPem);
            assignments.Add(new GatewayUpdateAssignment
            {
                GatewayId = gatewayId,
                ReleaseId = releaseId,
                SignedPayloadBase64 = signed.PayloadBase64,
                SignatureBase64 = signed.SignatureBase64,
                Status = "Pending",
                UpdatedAt = issuedAt.UtcDateTime
            });
        }

        await updateRepository.CreateReleaseAsync(release, assignments, cancellationToken).ConfigureAwait(false);
        return Ok(ApiResponse<object>.Ok(new
        {
            releaseId,
            version = release.Version,
            assignedGatewayCount = assignments.Count,
            keyId = management.ReleaseSigningKeyId
        }, "Signed release assigned to gateways."));
    }

    /// <summary>
    /// 根据网关身份获取已分配升级任务的清单和下载信息。
    /// </summary>
    [HttpGet("{gatewayId}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetAssignedUpdate(
        string gatewayId,
        CancellationToken cancellationToken)
    {
        if (options.Value.AgentTokens is not { Count: > 0 })
            return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse.Fail("Gateway agent authentication is not configured."));
        if (!tokenValidator.IsValid(gatewayId, Request.Headers.Authorization))
            return Unauthorized(ApiResponse.Fail("Invalid gateway agent credentials."));

        var assignment = await updateRepository.GetAssignmentAsync(gatewayId, cancellationToken).ConfigureAwait(false);
        if (assignment is null || assignment.Status is "Applied" or "RolledBack" or "Failed")
            return NoContent();

        var envelope = new GatewayUpdateEnvelope(
            assignment.ReleaseId,
            assignment.SignedPayloadBase64,
            assignment.SignatureBase64,
            assignment.Status);
        return Ok(ApiResponse<GatewayUpdateEnvelope>.Ok(envelope));
    }

    /// <summary>
    /// 接收网关升级代理上报的执行阶段、结果和错误信息。
    /// </summary>
    [HttpPost("{gatewayId}/{releaseId}/status")]
    [AllowAnonymous]
    public async Task<IActionResult> ReportUpdateStatus(
        string gatewayId,
        string releaseId,
        [FromBody] GatewayUpdateStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (options.Value.AgentTokens is not { Count: > 0 })
            return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse.Fail("Gateway agent authentication is not configured."));
        if (!tokenValidator.IsValid(gatewayId, Request.Headers.Authorization))
            return Unauthorized(ApiResponse.Fail("Invalid gateway agent credentials."));
        if (!Guid.TryParseExact(releaseId, "N", out _))
            return BadRequest(ApiResponse.Fail("Invalid release ID."));

        var assignment = await updateRepository.GetAssignmentAsync(gatewayId, cancellationToken).ConfigureAwait(false);
        if (assignment is null || !string.Equals(assignment.ReleaseId, releaseId, StringComparison.Ordinal))
            return Conflict(ApiResponse.Fail("The update assignment is no longer current."));
        if (!CanTransition(assignment.Status, request.Status))
            return Conflict(ApiResponse.Fail($"Update status cannot transition from {assignment.Status} to {request.Status}."));

        var updated = await updateRepository.UpdateStatusAsync(
            gatewayId,
            releaseId,
            request.Status,
            string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim(),
            cancellationToken).ConfigureAwait(false);
        if (!updated)
            return Conflict(ApiResponse.Fail("The update assignment changed while reporting status."));

        return Ok(ApiResponse.Ok("Update status recorded."));
    }

    private static bool CanTransition(string current, string requested)
    {
        if (string.Equals(current, requested, StringComparison.Ordinal))
            return true;

        return current switch
        {
            "Pending" => requested is "Downloading" or "Failed",
            "Downloading" => requested is "Verifying" or "Failed",
            "Verifying" => requested is "Applying" or "Failed",
            "Applying" => requested is "Applied" or "RolledBack" or "Failed",
            _ => false
        };
    }
}
