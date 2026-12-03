using Microsoft.AspNetCore.Http;

namespace KJWebsite.BuildingBlocks;

public static class ApiError
{
    /// <summary>The one message every field in an <c>errors</c> map carries. The frontend matches this exact text.</summary>
    public const string InvalidFieldMessage = "This field is missing or invalid.";

    private static readonly string[] InvalidFieldMessages = [InvalidFieldMessage];

    public static IResult Create(HttpContext context, int statusCode, string code, string message) =>
        ProblemDetailsFactory.Create(context, statusCode, code, message);

    /// <summary>
    /// A 400 VALIDATION_ERROR naming the invalid fields: the detail sentence lists them once each in first-seen order,
    /// and an <c>errors</c> map (field to one message) repeats the same names. An empty list gives no <c>errors</c> member.
    /// A caller whose sentence adds a hint to a field name (for example "reason (3-500 characters)") passes it as <paramref name="detail"/>.
    /// </summary>
    public static IResult Invalid(HttpContext context, IEnumerable<string> fields, string? detail = null)
    {
        var invalid = fields.Distinct().ToList();
        var result = Create(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", detail ?? $"Invalid fields: {string.Join(", ", invalid)}.");
        if (invalid.Count > 0 && result is IValueHttpResult { Value: Microsoft.AspNetCore.Mvc.ProblemDetails problem })
        {
            problem.Extensions["errors"] = invalid.ToDictionary(field => field, _ => InvalidFieldMessages);
        }

        return result;
    }
}
