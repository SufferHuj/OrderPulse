using Microsoft.AspNetCore.Mvc;

namespace OrderPulse.Api.Errors;

public sealed class DomainException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }
    public string Title { get; }

    public DomainException(int statusCode, string errorCode, string title, string detail)
        : base(detail)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        Title = title;
    }

    public static DomainException BadRequest(string errorCode, string detail) =>
        new(StatusCodes.Status400BadRequest, errorCode, "Bad Request", detail);

    public static DomainException Unauthorized(string errorCode, string detail) =>
        new(StatusCodes.Status401Unauthorized, errorCode, "Unauthorized", detail);

    public static DomainException Forbidden(string errorCode, string detail) =>
        new(StatusCodes.Status403Forbidden, errorCode, "Forbidden", detail);

    public static DomainException NotFound(string errorCode, string detail) =>
        new(StatusCodes.Status404NotFound, errorCode, "Not Found", detail);

    public static DomainException Conflict(string errorCode, string detail) =>
        new(StatusCodes.Status409Conflict, errorCode, "Conflict", detail);

    public static DomainException Unprocessable(string errorCode, string detail) =>
        new(StatusCodes.Status422UnprocessableEntity, errorCode, "Unprocessable Entity", detail);
}

public static class ProblemDetailsHelper
{
    public static ProblemDetails Create(HttpContext context, int statusCode, string errorCode, string title, string detail)
    {
        var problem = new ProblemDetails
        {
            Type = $"https://orderpulse.dev/errors/{errorCode.ToLowerInvariant()}",
            Title = title,
            Status = statusCode,
            Detail = detail,
            Instance = context.Request.Path
        };
        problem.Extensions["error_code"] = errorCode;
        problem.Extensions["trace_id"] = context.TraceIdentifier;
        return problem;
    }

    public static IResult Result(HttpContext context, int statusCode, string errorCode, string title, string detail)
    {
        var problem = Create(context, statusCode, errorCode, title, detail);
        return Results.Problem(problem);
    }
}
