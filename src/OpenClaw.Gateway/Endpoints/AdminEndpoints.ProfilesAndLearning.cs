using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using OpenClaw.Agent;
using OpenClaw.Agent.Execution;
using OpenClaw.Agent.Plugins;
using OpenClaw.Channels;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Pipeline;
using OpenClaw.Core.Plugins;
using OpenClaw.Core.Security;
using OpenClaw.Core.Skills;
using OpenClaw.Core.Validation;
using OpenClaw.Gateway;
using OpenClaw.Gateway.Bootstrap;
using OpenClaw.Gateway.Composition;
using OpenClaw.Gateway.Models;
using QRCoder;

namespace OpenClaw.Gateway.Endpoints;

internal static partial class AdminEndpoints
{
    private static readonly CoreJsonContext HarnessComparisonJson = new(new JsonSerializerOptions(CoreJsonContext.Default.Options)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    });

    private static readonly CoreJsonContext HarnessProposalRequestJson = new(new JsonSerializerOptions(CoreJsonContext.Default.Options)
    {
        AllowDuplicateProperties = false
    });

    private static void MapProfilesAndLearningEndpoints(WebApplication app, AdminEndpointServices services)
    {
        var startup = services.Startup;
        var runtime = services.Runtime;
        var browserSessions = services.BrowserSessions;
        var profileStore = services.ProfileStore;
        var proposalStore = services.ProposalStore;
        var learningService = services.LearningService;
        var operations = services.Operations;

        app.MapGet("/admin/profiles", async (HttpContext ctx) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: "admin.profiles");
            if (authResult.Failure is not null)
                return authResult.Failure;

            var profiles = await profileStore.ListProfilesAsync(ctx.RequestAborted);
            return Results.Json(
                new IntegrationProfilesResponse { Items = profiles },
                CoreJsonContext.Default.IntegrationProfilesResponse);
        });

        app.MapGet("/admin/profiles/export", async (HttpContext ctx, string? actorId = null, bool includeProposals = true) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: "admin.profiles.export");
            if (authResult.Failure is not null)
                return authResult.Failure;

            var normalizedActorId = string.IsNullOrWhiteSpace(actorId) ? null : actorId.Trim();
            var profiles = await profileStore.ListProfilesAsync(ctx.RequestAborted);
            if (!string.IsNullOrWhiteSpace(normalizedActorId))
            {
                profiles = profiles
                    .Where(profile => string.Equals(profile.ActorId, normalizedActorId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }

            IReadOnlyList<LearningProposal> proposals = [];
            if (includeProposals)
            {
                proposals = await proposalStore.ListProposalsAsync(status: null, kind: null, ctx.RequestAborted);
                if (!string.IsNullOrWhiteSpace(normalizedActorId))
                {
                    proposals = proposals
                        .Where(item => ProposalMatchesActor(item, normalizedActorId))
                        .ToArray();
                }
            }

            return Results.Json(
                new ProfileExportBundle
                {
                    ExportedAtUtc = DateTimeOffset.UtcNow,
                    Profiles = profiles,
                    Proposals = proposals
                },
                CoreJsonContext.Default.ProfileExportBundle);
        });

        app.MapPost("/admin/profiles/import", async (HttpContext ctx) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.profiles.mutate");
            if (authResult.Failure is not null)
                return authResult.Failure;
            var auth = authResult.Authorization!;

            var requestPayload = await ReadJsonBodyAsync(ctx, CoreJsonContext.Default.ProfileExportBundle);
            if (requestPayload.Failure is not null)
                return requestPayload.Failure;

            var bundle = requestPayload.Value;
            if (bundle is null)
            {
                return Results.BadRequest(new MutationResponse
                {
                    Success = false,
                    Error = "Profile import payload is required."
                });
            }

            var importedProfiles = 0;
            var importedProposals = 0;

            foreach (var profile in bundle.Profiles.Where(static profile => !string.IsNullOrWhiteSpace(profile.ActorId)))
            {
                await profileStore.SaveProfileAsync(NormalizeProfile(profile), ctx.RequestAborted);
                importedProfiles++;
            }

            foreach (var proposal in bundle.Proposals.Where(static proposal => !string.IsNullOrWhiteSpace(proposal.Id)))
            {
                await proposalStore.SaveProposalAsync(proposal, ctx.RequestAborted);
                importedProposals++;
            }

            operations.RuntimeEvents.Append(new RuntimeEventEntry
            {
                Id = $"evt_{Guid.NewGuid():N}"[..20],
                TimestampUtc = DateTimeOffset.UtcNow,
                Component = "profiles",
                Action = "imported",
                Severity = "info",
                Summary = $"Imported {importedProfiles} profiles and {importedProposals} learning proposals."
            });
            RecordOperatorAudit(
                ctx,
                operations,
                auth,
                "profiles_import",
                string.IsNullOrWhiteSpace(bundle.Profiles.FirstOrDefault()?.ActorId) ? "bulk" : bundle.Profiles.First().ActorId,
                $"Imported {importedProfiles} profiles and {importedProposals} learning proposals.",
                success: true,
                before: null,
                after: new { importedProfiles, importedProposals });

            return Results.Json(
                new ProfileImportResponse
                {
                    Success = true,
                    ProfilesImported = importedProfiles,
                    ProposalsImported = importedProposals,
                    Message = "Profiles imported."
                },
                CoreJsonContext.Default.ProfileImportResponse);
        });

        app.MapGet("/admin/profiles/{actorId}", async (HttpContext ctx, string actorId) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: "admin.profiles");
            if (authResult.Failure is not null)
                return authResult.Failure;

            var profile = await profileStore.GetProfileAsync(actorId, ctx.RequestAborted);
            if (profile is null)
            {
                return Results.NotFound(new OperationStatusResponse
                {
                    Success = false,
                    Error = "Profile not found."
                });
            }

            return Results.Json(
                new IntegrationProfileResponse { Profile = profile },
                CoreJsonContext.Default.IntegrationProfileResponse);
        });

        app.MapGet("/admin/learning/proposals", async (HttpContext ctx) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: "admin.learning");
            if (authResult.Failure is not null)
                return authResult.Failure;

            var status = ctx.Request.Query.TryGetValue("status", out var statusValues) ? statusValues.ToString() : null;
            var kind = ctx.Request.Query.TryGetValue("kind", out var kindValues) ? kindValues.ToString() : null;
            var component = ctx.Request.Query.TryGetValue("component", out var componentValues) ? componentValues.ToString() : null;
            var risk = ctx.Request.Query.TryGetValue("risk", out var riskValues) ? riskValues.ToString() : null;
            var items = await learningService.ListAsync(status, kind, component, risk, ctx.RequestAborted);
            return Results.Json(
                new LearningProposalListResponse { Items = items },
                CoreJsonContext.Default.LearningProposalListResponse);
        });

        app.MapPost("/admin/learning/proposals/harness-change", async (HttpContext ctx) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.learning.mutate");
            if (authResult.Failure is not null)
                return authResult.Failure;
            var auth = authResult.Authorization!;

            LearningProposal proposal;
            try
            {
                var requestPayload = await ReadJsonBodyAsync(ctx, HarnessProposalRequestJson.HarnessEvolutionProposalCreateRequest);
                if (requestPayload.Failure is not null)
                    return requestPayload.Failure;
                if (requestPayload.Value is null)
                    return Results.BadRequest(new MutationResponse { Success = false, Error = "Harness change proposal payload is required." });

                proposal = await learningService.CreateHarnessChangeProposalAsync(requestPayload.Value, ctx.RequestAborted, runtime.AgentRuntime);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new MutationResponse { Success = false, Error = "Harness change proposal JSON is malformed or contains unsupported candidate fields." });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new MutationResponse { Success = false, Error = ex.Message });
            }

            operations.RuntimeEvents.Append(new RuntimeEventEntry
            {
                Id = $"evt_{Guid.NewGuid():N}"[..20],
                TimestampUtc = DateTimeOffset.UtcNow,
                Component = "learning",
                Action = "harness_change_created",
                Severity = "info",
                Summary = $"Harness evolution proposal '{proposal.Id}' created for review."
            });
            RecordOperatorAudit(
                ctx,
                operations,
                auth,
                "learning_harness_change_create",
                proposal.Id,
                $"Created harness evolution proposal '{proposal.Id}'.",
                success: true,
                before: null,
                after: proposal);

            return Results.Json(proposal, CoreJsonContext.Default.LearningProposal);
        });

        app.MapPost("/admin/learning/proposals/harness-change/detect", async (HttpContext ctx) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.learning.mutate");
            if (authResult.Failure is not null)
                return authResult.Failure;
            var auth = authResult.Authorization!;

            var requestPayload = await ReadJsonBodyAsync(ctx, CoreJsonContext.Default.HarnessEvolutionDetectionRequest);
            if (requestPayload.Failure is not null)
                return requestPayload.Failure;

            var request = requestPayload.Value ?? new HarnessEvolutionDetectionRequest();
            HarnessEvolutionDetectionResponse response;
            try
            {
                response = await learningService.DetectHarnessChangeProposalsAsync(
                    operations.RuntimeEvents,
                    request,
                    ctx.RequestAborted);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new MutationResponse { Success = false, Error = ex.Message });
            }
            operations.RuntimeEvents.Append(new RuntimeEventEntry
            {
                Id = $"evt_{Guid.NewGuid():N}"[..20],
                TimestampUtc = DateTimeOffset.UtcNow,
                Component = "learning",
                Action = "harness_change_detection",
                Severity = "info",
                Summary = $"Harness evolution detection evaluated {response.GroupsEvaluated} groups and returned {response.Proposals.Count} proposals."
            });
            RecordOperatorAudit(
                ctx,
                operations,
                auth,
                "learning_harness_change_detect",
                "harness_change",
                $"Detected {response.Proposals.Count} harness evolution proposals.",
                success: true,
                before: null,
                after: response);

            return Results.Json(response, CoreJsonContext.Default.HarnessEvolutionDetectionResponse);
        });

        app.MapGet("/admin/learning/proposals/{id}", async (HttpContext ctx, string id) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: "admin.learning");
            if (authResult.Failure is not null)
                return authResult.Failure;

            var detail = await learningService.GetDetailAsync(id, ctx.RequestAborted);
            if (detail is null)
                return Results.NotFound(new MutationResponse { Success = false, Error = "Proposal not found." });

            return Results.Json(detail, CoreJsonContext.Default.LearningProposalDetailResponse);
        });

        app.MapGet("/admin/learning/proposals/{id}/candidate-validation", async (HttpContext ctx, string id) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: "admin.learning");
            if (authResult.Failure is not null)
                return authResult.Failure;

            var result = await learningService.RevalidateHarnessCandidateAsync(id, runtime.AgentRuntime, ctx.RequestAborted);
            return result is null
                ? Results.NotFound(new MutationResponse { Success = false, Error = "Typed candidate not found." })
                : Results.Json(result, CoreJsonContext.Default.HarnessCandidateValidationResult);
        });

        app.MapPost("/admin/learning/proposals/{id}/comparisons", async (HttpContext ctx, string id) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.learning.mutate");
            if (authResult.Failure is not null)
                return authResult.Failure;

            var auth = authResult.Authorization!;
            try
            {
                var body = await ReadJsonBodyAsync(ctx, HarnessComparisonJson.HarnessComparisonEnvelope, 256 * 1024);
                if (body.Failure is not null)
                {
                    RecordOperatorAudit(ctx, operations, auth, "harness_comparison_import", id,
                        "Rejected invalid or untrusted comparison evidence.", success: false, before: null, after: null);
                    return body.Failure;
                }
                if (body.Value is not null && await HarnessComparisonImport.ImportAsync(id, body.Value,
                    startup.Config.Learning, learningService, runtime.AgentRuntime, services.EvidenceBundles,
                    services.GovernanceLedger, EndpointHelpers.GetOperatorActorId(ctx, auth), ctx.RequestAborted) is { } bundle)
                {
                    RecordOperatorAudit(ctx, operations, auth, "harness_comparison_import", bundle.Id,
                        "Imported signed comparison evidence.", success: true, before: null, after: null);
                    return Results.Json(bundle, CoreJsonContext.Default.EvidenceBundle);
                }
            }
            catch (HarnessDeploymentConflictException ex)
            {
                RecordOperatorAudit(ctx, operations, auth, "harness_comparison_import", id, ex.Message,
                    success: false, before: null, after: null);
                return Results.Conflict(new MutationResponse { Success = false, Error = ex.Message });
            }
            catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException)
            {
                // Do not echo evaluator key material or malformed report contents.
            }
            RecordOperatorAudit(ctx, operations, auth, "harness_comparison_import", id,
                "Rejected invalid or untrusted comparison evidence.", success: false, before: null, after: null);
            return Results.BadRequest(new MutationResponse { Success = false, Error = "Invalid or untrusted harness comparison." });
        });

        async Task<IResult> DeployAsync(HttpContext ctx, string id, EndpointHelpers.OperatorAuthorizationResult auth,
            bool rollback, string? reason = null)
        {
            var action = rollback ? "harness_rollback" : "harness_apply";
            void AuditRejection(string summary) =>
                RecordOperatorAudit(ctx, operations, auth, action, id, summary, success: false, before: null, after: null);

            if (!startup.Config.Learning.HarnessApplyEnabled)
                return Results.BadRequest(new MutationResponse { Success = false, Error = "Harness application is disabled." });

            try
            {
                HarnessApplyRequest? approval = null;
                if (!rollback)
                {
                    var body = await ReadJsonBodyAsync(ctx, HarnessComparisonJson.HarnessApplyRequest, 4096);
                    if (body.Failure is not null)
                        return body.Failure;
                    if (body.Value is null)
                        return Results.BadRequest(new MutationResponse { Success = false, Error = "Deployment binding required." });
                    approval = body.Value;
                }
                var deployment = ctx.RequestServices.GetRequiredService<HarnessDeploymentService>();
                var proposal = await deployment.ChangeAsync(id, approval, rollback, runtime.AgentRuntime,
                    EndpointHelpers.GetOperatorActorId(ctx, auth), ctx.RequestAborted, reason);
                RecordOperatorAudit(ctx, operations, auth, action, id,
                    proposal.HarnessApplication!.State, success: true, before: null, after: null);
                return Results.Json(proposal, CoreJsonContext.Default.LearningProposal);
            }
            catch (HarnessDeploymentConflictException ex)
            {
                AuditRejection("Rejected because the deployment state or binding conflicts.");
                return Results.Conflict(new MutationResponse { Success = false, Error = ex.Message });
            }
            catch (Exception ex) when (ex is JsonException or CryptographicException or ArgumentException or FormatException)
            {
                AuditRejection("Rejected invalid deployment binding or evidence.");
                return Results.BadRequest(new MutationResponse { Success = false, Error = "Invalid deployment binding or evidence." });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AuditRejection("Deployment storage was busy or unavailable.");
                return Results.Conflict(new MutationResponse { Success = false, Error = "Deployment storage is busy or unavailable." });
            }
        }

        app.MapPost("/admin/learning/proposals/{id}/apply", async (HttpContext ctx, string id) =>
        {
            var auth = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.learning.mutate");
            return auth.Failure ?? await DeployAsync(ctx, id, auth.Authorization!, rollback: false);
        });

        app.MapPost("/admin/learning/proposals/{id}/approve", async (HttpContext ctx, string id) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.learning.mutate");
            if (authResult.Failure is not null)
                return authResult.Failure;
            var auth = authResult.Authorization!;

            var before = await learningService.GetDetailAsync(id, ctx.RequestAborted);
            if (before?.Proposal is { Kind: LearningProposalKind.HarnessChange, Status: LearningProposalStatus.Pending } pendingHarnessApproval)
            {
                var linked = await RecordHarnessEvolutionGovernanceDecisionAsync(
                    ctx,
                    services,
                    auth,
                    pendingHarnessApproval,
                    GovernanceDecisions.Approved,
                    "Harness evolution proposal approved for manual application.",
                    ctx.RequestAborted);
                if (linked is null)
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            var approved = await learningService.ApproveAsync(id, runtime.AgentRuntime, ctx.RequestAborted);
            if (approved is null)
                return Results.NotFound(new MutationResponse { Success = false, Error = "Proposal not found." });

            var approvalSucceeded = string.Equals(approved.Status, LearningProposalStatus.Approved, StringComparison.OrdinalIgnoreCase);
            var action = approvalSucceeded ? "approved" : "rejected";
            operations.RuntimeEvents.Append(new RuntimeEventEntry
            {
                Id = $"evt_{Guid.NewGuid():N}"[..20],
                TimestampUtc = DateTimeOffset.UtcNow,
                ChannelId = approved.ProfileUpdate?.ChannelId ?? approved.AutomationDraft?.DeliveryChannelId,
                SenderId = approved.ProfileUpdate?.SenderId ?? approved.AutomationDraft?.DeliveryRecipientId,
                Component = "learning",
                Action = action,
                Severity = approvalSucceeded ? "info" : "warning",
                Summary = approvalSucceeded
                    ? $"Learning proposal '{approved.Id}' approved."
                    : $"Learning proposal '{approved.Id}' rejected during approval validation."
            });
            RecordOperatorAudit(
                ctx,
                operations,
                auth,
                approvalSucceeded ? "learning_approve" : "learning_reject",
                approved.Id,
                approvalSucceeded
                    ? $"Approved learning proposal '{approved.Id}'."
                    : $"Rejected learning proposal '{approved.Id}' during approval validation.",
                success: approvalSucceeded,
                before,
                after: approved);

            return Results.Json(approved, CoreJsonContext.Default.LearningProposal);
        });

        app.MapPost("/admin/learning/proposals/{id}/reject", async (HttpContext ctx, string id) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.learning.mutate");
            if (authResult.Failure is not null)
                return authResult.Failure;
            var auth = authResult.Authorization!;

            var requestPayload = await ReadJsonBodyAsync(ctx, CoreJsonContext.Default.LearningProposalReviewRequest);
            if (requestPayload.Failure is not null)
                return requestPayload.Failure;

            var before = await learningService.GetDetailAsync(id, ctx.RequestAborted);
            if (before?.Proposal is { Kind: LearningProposalKind.HarnessChange, Status: LearningProposalStatus.Pending } pendingHarnessRejection)
            {
                var linked = await RecordHarnessEvolutionGovernanceDecisionAsync(
                    ctx,
                    services,
                    auth,
                    pendingHarnessRejection,
                    GovernanceDecisions.Rejected,
                    string.IsNullOrWhiteSpace(requestPayload.Value?.Reason)
                        ? "Harness evolution proposal rejected."
                        : requestPayload.Value!.Reason!,
                    ctx.RequestAborted);
                if (linked is null)
                    return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            var rejected = await learningService.RejectAsync(id, requestPayload.Value?.Reason, ctx.RequestAborted);
            if (rejected is null)
                return Results.NotFound(new MutationResponse { Success = false, Error = "Proposal not found." });

            operations.RuntimeEvents.Append(new RuntimeEventEntry
            {
                Id = $"evt_{Guid.NewGuid():N}"[..20],
                TimestampUtc = DateTimeOffset.UtcNow,
                ChannelId = rejected.ProfileUpdate?.ChannelId ?? rejected.AutomationDraft?.DeliveryChannelId,
                SenderId = rejected.ProfileUpdate?.SenderId ?? rejected.AutomationDraft?.DeliveryRecipientId,
                Component = "learning",
                Action = "rejected",
                Severity = "info",
                Summary = $"Learning proposal '{rejected.Id}' rejected."
            });
            RecordOperatorAudit(ctx, operations, auth, "learning_reject", rejected.Id, $"Rejected learning proposal '{rejected.Id}'.", success: true, before, after: rejected);

            return Results.Json(rejected, CoreJsonContext.Default.LearningProposal);
        });

        app.MapPost("/admin/learning/proposals/{id}/rollback", async (HttpContext ctx, string id) =>
        {
            var authResult = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: "admin.learning.mutate");
            if (authResult.Failure is not null)
                return authResult.Failure;
            var auth = authResult.Authorization!;

            var requestPayload = await ReadJsonBodyAsync(ctx, CoreJsonContext.Default.LearningProposalReviewRequest);
            if (requestPayload.Failure is not null)
                return requestPayload.Failure;

            var before = await learningService.GetDetailAsync(id, ctx.RequestAborted);
            if (before?.Proposal is null)
            {
                // A staged or blocked deployment can be cancelled from its journal after the proposal file is lost.
                if (startup.Config.Learning.HarnessApplyEnabled &&
                    await ctx.RequestServices.GetRequiredService<HarnessDeploymentService>().MayHaveVersionAsync(id, ctx.RequestAborted))
                    return await DeployAsync(ctx, id, auth, rollback: true, requestPayload.Value?.Reason);
                return Results.NotFound(new MutationResponse { Success = false, Error = "Proposal not found." });
            }

            if (before.Proposal.Kind == LearningProposalKind.HarnessChange)
                return await DeployAsync(ctx, id, auth, rollback: true, requestPayload.Value?.Reason);

            if (!before.CanRollback)
            {
                return Results.BadRequest(new MutationResponse
                {
                    Success = false,
                    Error = "Proposal is not in a rollbackable state."
                });
            }

            LearningProposal? rolledBack;
            try
            {
                rolledBack = await learningService.RollbackAsync(id, requestPayload.Value?.Reason, runtime.AgentRuntime, ctx.RequestAborted);
            }
            catch (HarnessDeploymentConflictException ex)
            {
                RecordOperatorAudit(ctx, operations, auth, "learning_rollback", id,
                    "Rejected because a harness deployment uses this skill.", success: false, before: null, after: null);
                return Results.Conflict(new MutationResponse { Success = false, Error = ex.Message });
            }
            if (rolledBack is null)
                return Results.NotFound(new MutationResponse { Success = false, Error = "Proposal not found." });
            if (!string.Equals(rolledBack.Status, LearningProposalStatus.RolledBack, StringComparison.OrdinalIgnoreCase) ||
                !rolledBack.RolledBack)
            {
                return Results.BadRequest(new MutationResponse
                {
                    Success = false,
                    Error = "Rollback could not be completed. Managed learning metadata was missing, did not match this proposal, or the target artifact no longer exists."
                });
            }

            operations.RuntimeEvents.Append(new RuntimeEventEntry
            {
                Id = $"evt_{Guid.NewGuid():N}"[..20],
                TimestampUtc = DateTimeOffset.UtcNow,
                ChannelId = rolledBack.ProfileUpdate?.ChannelId ?? rolledBack.AutomationDraft?.DeliveryChannelId,
                SenderId = rolledBack.ProfileUpdate?.SenderId ?? rolledBack.AutomationDraft?.DeliveryRecipientId,
                Component = "learning",
                Action = "rolled_back",
                Severity = "warning",
                Summary = $"Learning proposal '{rolledBack.Id}' rolled back."
            });
            RecordOperatorAudit(ctx, operations, auth, "learning_rollback", rolledBack.Id, $"Rolled back learning proposal '{rolledBack.Id}'.", success: true, before, after: rolledBack);

            return Results.Json(rolledBack, CoreJsonContext.Default.LearningProposal);
        });

    }

    private static async ValueTask<LearningProposal?> RecordHarnessEvolutionGovernanceDecisionAsync(
        HttpContext ctx,
        AdminEndpointServices services,
        EndpointHelpers.OperatorAuthorizationResult auth,
        LearningProposal proposal,
        string decision,
        string reason,
        CancellationToken ct)
    {
        if (proposal.HarnessEvolution is null)
        {
            throw new InvalidOperationException("Harness change proposals must include harness evolution metadata.");
        }

        var entry = await services.GovernanceLedger.CreateAsync(new GovernanceLedgerEntry
        {
            Decision = decision,
            Source = GovernanceLedgerSources.LearningProposal,
            ActionType = "harness_change_review",
            ActionSummary = proposal.Title,
            RiskLevel = proposal.RiskLevel,
            Scope = GovernanceScopes.Global,
            LearningProposalId = proposal.Id,
            SessionId = proposal.SourceSessionIds.FirstOrDefault(),
            ActorId = EndpointHelpers.GetOperatorActorId(ctx, auth),
            DecidedBy = auth.DisplayName ?? auth.Username ?? auth.AccountId ?? auth.AuthMode,
            DecisionReason = reason,
            Tags = ["learning", "harness_change"],
            Metadata = new GovernanceLedgerMetadata
            {
                CreatedBy = "admin.learning",
                Properties = new Dictionary<string, string>
                {
                    ["component"] = proposal.HarnessEvolution.Component,
                    ["applyMode"] = proposal.HarnessEvolution.ApplyMode
                }
            }
        }, ct);

        return await services.LearningService.LinkHarnessGovernanceLedgerAsync(proposal.Id, entry.Id, ct);
    }
}
