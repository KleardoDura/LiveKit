using Communication.Data;

namespace Communication.Endpoints;

public static class PeopleEndpoints
{
    public static void MapPeopleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("People");

        group.MapGet("/inmates", async (IPeopleRepository people, CancellationToken ct) =>
                Results.Ok(await people.GetInmatesAsync(ct)))
            .WithSummary("List all inmates")
            .WithDescription("Returns every inmate with all fields (id, registry number, full name, facility, created_at).")
            .Produces<IReadOnlyList<Inmate>>(StatusCodes.Status200OK);

        group.MapGet("/authorized-persons", async (IPeopleRepository people, CancellationToken ct) =>
                Results.Ok(await people.GetAuthorizedPersonsAsync(ct)))
            .WithSummary("List all authorized persons")
            .WithDescription("Returns every authorized visitor with all fields, including the inmate_id they are linked to.")
            .Produces<IReadOnlyList<AuthorizedPerson>>(StatusCodes.Status200OK);
    }
}
