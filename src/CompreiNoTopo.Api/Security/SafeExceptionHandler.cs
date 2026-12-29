using System.Diagnostics;
using CompreiNoTopo.Application.Abstractions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace CompreiNoTopo.Api.Security;

internal sealed class SafeExceptionHandler(IProblemDetailsService problems, ILogger<SafeExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (context.Response.HasStarted || ct.IsCancellationRequested) return false;
        var status = exception is BadHttpRequestException bad ? bad.StatusCode
            : exception is FirestoreUnavailableException ? StatusCodes.Status503ServiceUnavailable
            : context.Response.StatusCode >= 400 ? context.Response.StatusCode : 500;
        var trace = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
        logger.LogError("HTTP failure {Type} {Status} {TraceId}", exception.GetType().Name, status, trace);
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        var body = new ProblemDetails
        {
            Status = status,
            Title = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status),
            Type = "about:blank",
            Extensions = { ["traceId"] = trace }
        };
        if (!await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = body }))
            await context.Response.WriteAsJsonAsync(body, options: null, contentType: "application/problem+json", cancellationToken: ct);
        return true;
    }
}