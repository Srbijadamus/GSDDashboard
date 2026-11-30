using System.Text.Json;
using System.Text.RegularExpressions;
using GSDDashboard.API.Data.Models;
using GSDDashboard.API.Modules.Auth;
using GSDDashboard.API.Services;

namespace GSDDashboard.API.Modules.KioskTools;

public sealed record KioskCreateAgentRequest(
    string WindowsUsername,
    string FirstName,
    string LastName,
    string TeamLeader,
    string AgentGroup,
    string? EmployeeId,
    string? Engagement,
    string? InfosysEmail,
    string? EonEmail,
    int[]? WicCenters);

public sealed record KioskWicRoleAssignment(int WicCenterId, string? Role);

public sealed record KioskUpdateAgentRequest(
    string FirstName,
    string LastName,
    string TeamLeader,
    string AgentGroup,
    string? EmployeeId,
    string? Engagement,
    string? InfosysEmail,
    string? EonEmail,
    KioskWicRoleAssignment[]? WicCenters);

public sealed record KioskPackageRequest(string Hostname);

public static class KioskToolsEndpointMapper
{
    public static void MapKioskToolsEndpoints(this WebApplication app)
    {
        // Always enforced (independent of Auth:EnforceAuthorization): the Kiosk Tools
        // surface is DEV/RTM only. TEAM_LEAD and AGENT get 403; anonymous gets 401.
        app.Use(async (ctx, next) =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/api/kiosk-tools"))
            {
                await next();
                return;
            }
            var denied = CheckAccess(ctx);
            if (denied is not null)
            {
                await denied.ExecuteAsync(ctx);
                return;
            }
            await next();
        });

        app.MapGet("/api/kiosk-tools/wic-centers", async (IKioskProxy proxy, CancellationToken ct) =>
        {
            var (status, body) = await proxy.GetWicCentersAsync(ct);
            return ProxyResult(status, body);
        }).WithTags("Kiosk Tools");

        app.MapPost("/api/kiosk-tools/agent", async (KioskCreateAgentRequest req, IKioskProxy proxy, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.WindowsUsername) ||
                string.IsNullOrWhiteSpace(req.FirstName) ||
                string.IsNullOrWhiteSpace(req.LastName) ||
                string.IsNullOrWhiteSpace(req.TeamLeader) ||
                string.IsNullOrWhiteSpace(req.AgentGroup))
                return Results.BadRequest(new { error = "Windows username, first name, last name, team lead and group are required" });

            var (status, body) = await proxy.CreateAgentAsync(new
            {
                windows_username = req.WindowsUsername.Trim(),
                first_name = req.FirstName.Trim(),
                last_name = req.LastName.Trim(),
                team_leader = req.TeamLeader.Trim(),
                agent_group = req.AgentGroup.Trim().ToUpperInvariant(),
                employee_id = NullIfBlank(req.EmployeeId),
                engagement = NullIfBlank(req.Engagement),
                infosys_email = NullIfBlank(req.InfosysEmail),
                eon_email = NullIfBlank(req.EonEmail),
                wic_centers = req.WicCenters ?? Array.Empty<int>(),
            }, ct);
            return ProxyResult(status, body);
        }).WithTags("Kiosk Tools");

        app.MapGet("/api/kiosk-tools/agents/search", async (string? q, IKioskProxy proxy, CancellationToken ct) =>
        {
            var (status, body) = await proxy.SearchAgentsAsync(q ?? "", ct);
            return ProxyResult(status, body);
        }).WithTags("Kiosk Tools");

        app.MapPut("/api/kiosk-tools/agent/{id:int}", async (int id, KioskUpdateAgentRequest req, IKioskProxy proxy, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FirstName) ||
                string.IsNullOrWhiteSpace(req.LastName) ||
                string.IsNullOrWhiteSpace(req.TeamLeader) ||
                string.IsNullOrWhiteSpace(req.AgentGroup))
                return Results.BadRequest(new { error = "First name, last name, team lead and group are required" });

            var (status, body) = await proxy.UpdateAgentAsync(new
            {
                agent_id = id,
                first_name = req.FirstName.Trim(),
                last_name = req.LastName.Trim(),
                team_leader = req.TeamLeader.Trim(),
                agent_group = req.AgentGroup.Trim().ToUpperInvariant(),
                employee_id = NullIfBlank(req.EmployeeId),
                engagement = NullIfBlank(req.Engagement),
                infosys_email = NullIfBlank(req.InfosysEmail),
                eon_email = NullIfBlank(req.EonEmail),
                wic_centers = (req.WicCenters ?? Array.Empty<KioskWicRoleAssignment>())
                    .Select(c => new { wic_center_id = c.WicCenterId, role = string.IsNullOrWhiteSpace(c.Role) ? "BACKUP" : c.Role.Trim().ToUpperInvariant() })
                    .ToArray(),
            }, ct);
            return ProxyResult(status, body);
        }).WithTags("Kiosk Tools");

        app.MapPost("/api/kiosk-tools/package", async (KioskPackageRequest req, IKioskProxy proxy,
                                                     KioskPackageService pkg, CancellationToken ct) =>
        {
            var hostname = (req.Hostname ?? "").Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(hostname))
                return Results.BadRequest(new { error = "Computer name is required" });
            if (!Regex.IsMatch(hostname, @"^(?![0-9]+$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,13}[A-Za-z0-9])?$"))
                return Results.BadRequest(new { error = "Invalid computer name" });

            var (status, body) = await proxy.EnrollDeviceAsync(new { hostname }, ct);
            if (status < 200 || status >= 300)
                return ProxyResult(status, body);

            string deviceId, deviceToken;
            string? legacyFingerprint = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (!root.TryGetProperty("device_id", out var did) ||
                    !root.TryGetProperty("device_token", out var tok) ||
                    !root.TryGetProperty("hostname", out var hname) ||
                    did.ValueKind != JsonValueKind.String ||
                    tok.ValueKind != JsonValueKind.String)
                    return Results.Json(new { error = "Invalid enrollment response" }, statusCode: 502);
                deviceId = did.GetString()!;
                deviceToken = tok.GetString()!;
                if (root.TryGetProperty("legacy_key_fingerprint", out var fpr) &&
                    fpr.ValueKind == JsonValueKind.String)
                    legacyFingerprint = fpr.GetString();
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "Invalid enrollment response" }, statusCode: 502);
            }

            byte[] zip;
            try
            {
                zip = pkg.BuildZip(hostname, deviceId, deviceToken, legacyFingerprint);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 500);
            }

            // The token is deliberately not logged anywhere on this path.
            return Results.File(zip, "application/zip", $"{hostname}.zip");
        }).WithTags("Kiosk Tools");
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static IResult? CheckAccess(HttpContext ctx)
    {
        if (ctx.User.Identity?.IsAuthenticated != true)
            return Results.Json(new { error = "Authentication required" }, statusCode: 401);
        var role = ctx.User.FindFirst(AuthClaims.Role)?.Value;
        if (role is AppRoles.Dev or AppRoles.Rtm)
            return null;
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RBAC")
            .LogInformation("Kiosk Tools 403: role={Role} {Method} {Path}", role, ctx.Request.Method, ctx.Request.Path);
        return Results.Json(new { error = "Forbidden" }, statusCode: 403);
    }

    private static IResult ProxyResult(int status, string body)
    {
        if (status >= 200 && status < 300)
            return Results.Content(body, "application/json", statusCode: status);

        // The kiosk server answers FastAPI HTTPException as {"detail": "..."} — normalise
        // to the {"error": "..."} shape the Pulse frontend already reads.
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
                    message = d.GetString();
                else if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                    message = e.GetString();
            }
        }
        catch (JsonException)
        {
            // keep the fallback message below
        }
        return Results.Json(new { error = message ?? $"Kiosk server error ({status})" }, statusCode: status);
    }
}
