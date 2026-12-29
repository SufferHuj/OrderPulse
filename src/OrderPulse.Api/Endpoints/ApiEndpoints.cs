namespace OrderPulse.Api.Endpoints;

public static class ApiEndpoints
{
    public const string OperatorOrAdminPolicy = "OperatorOrAdmin";
    public const string AdminOnlyPolicy = "AdminOnly";

    public static void MapOrderPulseEndpoints(this WebApplication app)
    {
        var v1 = app.MapGroup("/api/v1");

        app.MapHealthAndInternalEndpoints(v1);
        v1.MapAuthEndpoints();
        v1.MapProductEndpoints();
        v1.MapOrderEndpoints();
    }
}
