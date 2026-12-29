// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.WorkerProxy.State;
using Microsoft.AspNetCore.Http;

namespace Azure.Functions.WorkerProxy.Management;

/// <summary>
/// Maps validated management requests and worker lifecycle outcomes to HTTP results.
/// </summary>
internal static class ManagementApiHandlers
{
    public static IResult GetWorkerReady(WorkerPodStateManager manager) =>
        manager.State.IsWorkerReady ? TypedResults.Ok() : TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Validates an assignment request and applies it to the pod, mapping the outcome to an HTTP result.
    /// </summary>
    /// <param name="request">The assignment request received from the platform.</param>
    /// <param name="manager">The owner of the current pod state.</param>
    /// <returns>
    /// HTTP 201 for a new assignment, HTTP 204 when the same assignment is replayed, HTTP 400 for an invalid request,
    /// HTTP 409 for a conflicting assignment or terminated worker, or HTTP 503 when the worker is not ready.
    /// </returns>
    public static IResult AssignWorker(WorkerAssignRequest request, WorkerPodStateManager manager)
    {
        if (!WorkerAssignRequestValidator.TryCreateAssignment(
            request, out WorkerAssignment? assignment, out MtlsCredentials? mtlsCredentials, out IReadOnlyList<RequestValidationError> errors))
        {
            return ValidationError(errors);
        }

        WorkerAssignmentResult? result = null;
        try
        {
            result = manager.Assign(assignment, mtlsCredentials);
        }
        finally
        {
            if (result is not WorkerAssignmentResult.Created)
            {
                mtlsCredentials.Dispose();
            }
        }

        return result switch
        {
            WorkerAssignmentResult.Created => TypedResults.Created("/admin/worker/assignment"),
            WorkerAssignmentResult.AlreadyAssigned => TypedResults.NoContent(),
            WorkerAssignmentResult.WorkerNotReady => Error(
                StatusCodes.Status503ServiceUnavailable, WorkerApiErrorCodes.WorkerNotReady, "The worker pod is not accepting assignment."),
            WorkerAssignmentResult.AssignmentConflict => Error(
                StatusCodes.Status409Conflict, WorkerApiErrorCodes.AssignmentConflict, "The pod is already assigned to a different assignment."),
            WorkerAssignmentResult.WorkerTerminated => Error(
                StatusCodes.Status409Conflict, WorkerApiErrorCodes.WorkerTerminated, "The assigned worker stream has terminated."),
            _ => throw new InvalidOperationException("Unexpected worker assignment result.")
        };
    }

    /// <summary>
    /// Parses the optional revision query and returns or polls worker state, honoring request cancellation.
    /// </summary>
    public static async Task<IResult> GetWorkerStateAsync(HttpRequest request, WorkerPodStateManager manager)
    {
        if (!TryGetLastKnownRevision(request.Query, out long? lastKnownRevision))
        {
            return InvalidRevision();
        }

        return await GetInstanceStateAsync(lastKnownRevision, manager, request.HttpContext.RequestAborted);
    }

    /// <summary>
    /// Returns the current infrastructure checkpoint, or polls when the caller's checkpoint is unchanged.
    /// </summary>
    /// <param name="previousState">The caller's last checkpoint, or <see langword="null"/> for an immediate snapshot.</param>
    /// <param name="request">The HTTP request whose cancellation aborts the poll.</param>
    /// <param name="manager">The owner of the current pod state.</param>
    /// <returns>The current checkpoint, or HTTP 204 when the poll times out without a change.</returns>
    public static async Task<IResult> PostInfraInstanceStateAsync(
        WorkerOriginState? previousState,
        HttpRequest request,
        WorkerPodStateManager manager)
    {
        CancellationToken cancellationToken = request.HttpContext.RequestAborted;
        cancellationToken.ThrowIfCancellationRequested();
        WorkerPodState snapshot = manager.State;
        WorkerOriginState current = WorkerOriginState.FromState(snapshot);
        if (snapshot.RemovalRequested || previousState is null || previousState != current)
        {
            return OriginStateResponse(current);
        }

        WorkerStatePollResult result = await manager.WaitForChangeAsync(current.RevisionId, cancellationToken);
        return result.State is { } state
            ? OriginStateResponse(WorkerOriginState.FromState(state))
            : TypedResults.NoContent();
    }

    public static async Task<IResult> GetInstanceStateAsync(
        long? revision,
        WorkerPodStateManager manager,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (revision is not { } lastKnownRevision)
        {
            return StateResponse(manager.State);
        }

        // Revisions never decrease, so a revision valid here remains valid when the manager registers the poll.
        if (lastKnownRevision < 0 || lastKnownRevision > manager.State.Revision)
        {
            return InvalidRevision();
        }

        WorkerStatePollResult result = await manager.WaitForChangeAsync(lastKnownRevision, cancellationToken);
        return result.State is { } state ? StateResponse(state) : TypedResults.NoContent();
    }

    internal static IResult InvalidRevision() =>
        ValidationError([new(WorkerApiErrorCodes.InvalidRevision, "lastKnownRevision")]);

    private static bool TryGetLastKnownRevision(IQueryCollection query, out long? lastKnownRevision)
    {
        lastKnownRevision = null;
        if (!query.TryGetValue("lastKnownRevision", out var revisions))
        {
            return true;
        }

        if (revisions is not [string value])
        {
            return false;
        }

        if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long revision))
        {
            return false;
        }

        lastKnownRevision = revision;
        return true;
    }

    private static IResult ValidationError(IReadOnlyList<RequestValidationError> errors) =>
        TypedResults.Json(new RequestValidationResponse(errors),
            WorkerProxyJsonContext.Default.RequestValidationResponse, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Error(int statusCode, string code, string detail) =>
        TypedResults.Json(new WorkerApiErrorResponse(new(code, detail)),
            WorkerProxyJsonContext.Default.WorkerApiErrorResponse, statusCode: statusCode);

    private static IResult StateResponse(WorkerPodState state) =>
        TypedResults.Json(WorkerInstanceState.FromState(state), WorkerProxyJsonContext.Default.WorkerInstanceState);

    private static IResult OriginStateResponse(WorkerOriginState state) =>
        TypedResults.Json(state, WorkerProxyJsonContext.Default.WorkerOriginState);
}
