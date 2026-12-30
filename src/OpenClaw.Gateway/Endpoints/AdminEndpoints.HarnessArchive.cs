using System.Text.Json;
using OpenClaw.Core.Models;

namespace OpenClaw.Gateway.Endpoints;

internal static partial class AdminEndpoints
{
    private static void MapHarnessArchiveEndpoints(WebApplication app, AdminEndpointServices services)
    {
        var archive = app.Services.GetService<HarnessEvidenceArchiveService>();
        var store = app.Services.GetService<HarnessEvidenceArchiveStore>();
        if (archive is null || store is null)
            return;

        const string scope = "admin.trajectory.export";
        var startup = services.Startup;
        var browserSessions = services.BrowserSessions;
        var operations = services.Operations;

        app.MapGet("/admin/harness/archive", async (HttpContext ctx) =>
        {
            var auth = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: scope);
            if (auth.Failure is not null)
                return auth.Failure;

            return await ExecuteArchiveRequestAsync(ctx, async () =>
                Results.Json(await store.ListAsync(ctx.RequestAborted), CoreJsonContext.Default.ListHarnessEvidenceManifest));
        });

        app.MapGet("/admin/harness/archive/{id}", async (HttpContext ctx, string id) =>
        {
            var auth = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: scope);
            if (auth.Failure is not null)
                return auth.Failure;
            if (!HarnessEvidenceArchiveStore.IsId(id))
                return ArchiveFailure(StatusCodes.Status400BadRequest, "Invalid archive run ID.");

            return await ExecuteArchiveRequestAsync(ctx, async () =>
            {
                var run = await store.ReadAsync(id, ctx.RequestAborted);
                return run is null
                    ? ArchiveFailure(StatusCodes.Status404NotFound, "Archive run is unavailable or expired.")
                    : Results.Json(run, CoreJsonContext.Default.HarnessEvidenceRun);
            });
        });

        app.MapGet("/admin/harness/archive/{id}/compare/{otherId}", async (HttpContext ctx, string id, string otherId) =>
        {
            var auth = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: false, endpointScope: scope);
            if (auth.Failure is not null)
                return auth.Failure;
            if (!HarnessEvidenceArchiveStore.IsId(id) || !HarnessEvidenceArchiveStore.IsId(otherId) || id == otherId)
                return ArchiveFailure(StatusCodes.Status400BadRequest, "Choose two distinct archive runs.");

            return await ExecuteArchiveRequestAsync(ctx, async () =>
            {
                if (await store.ReadAsync(id, ctx.RequestAborted) is not { } left ||
                    await store.ReadAsync(otherId, ctx.RequestAborted) is not { } right)
                    return ArchiveFailure(StatusCodes.Status404NotFound, "Archive run is unavailable or expired.");
                var comparison = HarnessReadTimeline.Compare(left, right);
                return comparison is null
                    ? ArchiveFailure(StatusCodes.Status409Conflict, "Choose complete turns from the same session and snapshot.")
                    : Results.Json(comparison, CoreJsonContext.Default.HarnessReadComparison);
            });
        });

        if (startup.Config.Learning.HarnessAnalyzerEnabled)
        {
            app.MapPost("/admin/harness/archive/analyze", async (HttpContext ctx) =>
            {
                var auth = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: scope);
                if (auth.Failure is not null)
                    return auth.Failure;
                if (!EndpointHelpers.IsRoleAllowed(auth.Authorization!.Role, "admin.learning.mutate", out _))
                    return ArchiveFailure(StatusCodes.Status403Forbidden, "Diagnosis requires learning mutation access.");

                return await ExecuteArchiveRequestAsync(ctx, async () =>
                {
                    var body = await ReadJsonBodyAsync(ctx, HarnessComparisonJson.HarnessAnalysisRequest, maxBytes: 4096);
                    if (body.Failure is not null)
                        return body.Failure;
                    if (body.Value is null)
                        return ArchiveFailure(StatusCodes.Status400BadRequest, "Missing diagnosis scope.");
                    if (ctx.RequestServices.GetService<HarnessLessonService>() is not { } analyzer)
                        return ArchiveFailure(StatusCodes.Status503ServiceUnavailable, "Isolated analyzer unavailable.");
                    try
                    {
                        var proposal = await analyzer.AnalyzeAsync(body.Value, services.Runtime.AgentRuntime, ctx.RequestAborted);
                        RecordOperatorAudit(ctx, operations, auth.Authorization!, "harness_analyze", proposal?.Id ?? "none",
                            "Analyzed scoped read failures.", success: true, before: null, after: null);
                        return proposal is null ? Results.NoContent() : Results.Json(proposal, CoreJsonContext.Default.LearningProposal);
                    }
                    catch (HarnessDeploymentConflictException ex)
                    {
                        return ArchiveFailure(StatusCodes.Status409Conflict, ex.Message);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        return ArchiveFailure(StatusCodes.Status400BadRequest, "The proposed lesson could not be validated.");
                    }
                    catch (Exception ex) when (ex is HarnessAnalyzerUnavailableException or System.ComponentModel.Win32Exception or PlatformNotSupportedException ||
                        ex is OperationCanceledException && !ctx.RequestAborted.IsCancellationRequested)
                    {
                        return ArchiveFailure(StatusCodes.Status503ServiceUnavailable, "Isolated analyzer unavailable. Check the configured worker directory and platform support.");
                    }
                });
            });
        }

        app.MapPost("/admin/harness/archive", async (HttpContext ctx) =>
        {
            var auth = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: scope);
            if (auth.Failure is not null)
                return auth.Failure;
            if (!EndpointHelpers.IsRoleAllowed(auth.Authorization!.Role, "admin.harness.mutate", out _))
                return ArchiveFailure(StatusCodes.Status403Forbidden, "Harness archive creation requires mutation access.");

            return await ExecuteArchiveRequestAsync(ctx, async () =>
            {
                var request = await ReadJsonBodyAsync(ctx, CoreJsonContext.Default.CaptureHarnessEvidenceRequest, maxBytes: 4096);
                if (request.Failure is not null)
                    return request.Failure;

                if (request.Value is not { SessionId: { Length: > 0 and <= 512 } sessionId, TurnId: var turnId } ||
                    string.IsNullOrWhiteSpace(sessionId) || !HarnessEvidenceArchiveStore.IsId(turnId))
                {
                    return ArchiveFailure(StatusCodes.Status400BadRequest, "A session ID and runtime turn ID are required.");
                }

                Session? input = null;
                var sessions = services.Runtime.SessionManager;
                await using (await sessions.AcquireSessionLockAsync(sessionId, ctx.RequestAborted))
                {
                    var session = await sessions.LoadAsync(sessionId, ctx.RequestAborted);
                    if (session is not null)
                    {
                        input = new Session
                        {
                            Id = session.Id,
                            ChannelId = session.ChannelId,
                            SenderId = session.SenderId,
                            HarnessTurnAttributions = session.HarnessTurnAttributions,
                            History = session.History.Select(turn => turn with { ToolCalls = turn.ToolCalls?.ToList() }).ToList()
                        };
                    }
                }

                if (input is null)
                    return ArchiveFailure(StatusCodes.Status404NotFound, "Source session is unavailable or expired.");

                var manifest = await archive.CaptureAsync(input, turnId, ctx.RequestAborted);
                if (manifest is null)
                    return ArchiveFailure(StatusCodes.Status507InsufficientStorage, "The harness archive is full.");

                RecordOperatorAudit(ctx, operations, auth.Authorization!, "harness_archive_capture", manifest.Id,
                    "Captured retained harness evidence.", success: true, before: null, after: null);
                return Results.Json(manifest, CoreJsonContext.Default.HarnessEvidenceManifest, statusCode: StatusCodes.Status201Created);
            });
        });

        app.MapPost("/admin/harness/archive/{id}/feedback", async (HttpContext ctx, string id) =>
        {
            var auth = AuthorizeOperator(ctx, startup, browserSessions, operations, requireCsrf: true, endpointScope: scope);
            if (auth.Failure is not null)
                return auth.Failure;
            if (!EndpointHelpers.IsRoleAllowed(auth.Authorization!.Role, "admin.harness.mutate", out _))
                return ArchiveFailure(StatusCodes.Status403Forbidden, "Harness archive feedback requires mutation access.");

            return await ExecuteArchiveRequestAsync(ctx, async () =>
            {
                // JSON may escape each of the 2,000 allowed characters as six bytes.
                var request = await ReadJsonBodyAsync(ctx, CoreJsonContext.Default.AppendHarnessFeedbackRequest, maxBytes: 16 * 1024);
                if (request.Failure is not null)
                    return request.Failure;
                if (!HarnessEvidenceArchiveStore.IsId(id) ||
                    request.Value?.Note is not { Length: > 0 and <= 2000 } note || string.IsNullOrWhiteSpace(note))
                {
                    return ArchiveFailure(StatusCodes.Status400BadRequest, "A valid archive ID and feedback of at most 2000 characters are required.");
                }

                var actor = EndpointHelpers.GetOperatorActorId(ctx, auth.Authorization!);
                var outcome = await archive.AppendFeedbackAsync(id, actor, note, ctx.RequestAborted);
                if (outcome is null)
                    return ArchiveFailure(StatusCodes.Status404NotFound, "Archive run is unavailable or expired.");

                RecordOperatorAudit(ctx, operations, auth.Authorization!, "harness_archive_feedback", id,
                    "Appended operator feedback to harness evidence.", success: true, before: null, after: null);
                return Results.Json(outcome, CoreJsonContext.Default.HarnessEvidenceOutcome, statusCode: StatusCodes.Status201Created);
            });
        });
    }

    private static async Task<IResult> ExecuteArchiveRequestAsync(HttpContext ctx, Func<Task<IResult>> execute)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        try
        {
            return await execute();
        }
        catch (HarnessEvidenceCapacityException ex)
        {
            return ArchiveFailure(StatusCodes.Status413PayloadTooLarge, ex.Message);
        }
        catch (HarnessEvidenceSourceUnavailableException)
        {
            return ArchiveFailure(StatusCodes.Status404NotFound, "Source turn is unavailable or expired.");
        }
        catch (JsonException)
        {
            return ArchiveFailure(StatusCodes.Status400BadRequest, "Invalid JSON for the harness archive request.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("HarnessEvidenceArchive")
                .LogWarning("Harness evidence archive is unavailable ({Failure}).", ex.GetType().Name);
            return ArchiveFailure(StatusCodes.Status503ServiceUnavailable, "Harness evidence archive storage is unavailable.");
        }
    }

    private static IResult ArchiveFailure(int statusCode, string error)
        => Results.Json(new OperationStatusResponse { Success = false, Error = error },
            CoreJsonContext.Default.OperationStatusResponse, statusCode: statusCode);
}
