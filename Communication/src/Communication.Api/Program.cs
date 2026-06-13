using System.Reflection;
using System.Text.Json.Serialization;
using Communication.Compositing;
using Communication.Data;
using Communication.Endpoints;
using Communication.LiveKit;
using Communication.Options;
using Communication.Storage;
using Dapper;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);

// Dapper: map snake_case columns (room_name) to PascalCase members (RoomName).
DefaultTypeMap.MatchNamesWithUnderscores = true;

// Config bound from the flat env keys the docker-compose `.env` provides.
var options = CommunicationOptions.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(options);

// Serialize enums as strings (e.g. personType: "Inmate") in requests/responses.
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Data
builder.Services.AddSingleton<IDbConnectionFactory, SqlConnectionFactory>();
builder.Services.AddSingleton<IVisitRepository, VisitRepository>();
builder.Services.AddSingleton<IRawTrackRepository, RawTrackRepository>();
builder.Services.AddSingleton<ICompositeJobRepository, CompositeJobRepository>();
builder.Services.AddSingleton<IRecordingRepository, RecordingRepository>();
builder.Services.AddSingleton<IAuditRepository, AuditRepository>();
builder.Services.AddSingleton<IPeopleRepository, PeopleRepository>();

// LiveKit + storage + compositing
builder.Services.AddSingleton<ILiveKitService, LiveKitService>();
builder.Services.AddSingleton<WebhookProcessor>();
builder.Services.AddSingleton<IObjectStorage, S3ObjectStorage>();
builder.Services.AddSingleton<IFfmpegCompositor, FfmpegCompositor>();

// Hosted services run in registration order: wait for the DB, seed dummy data,
// then run the in-process compositor.
builder.Services.AddHostedService<DatabaseReadinessService>();
builder.Services.AddHostedService<DataSeeder>();
builder.Services.AddHostedService<CompositorWorker>();

// Swagger / OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Communication API",
        Version = "v1",
        Description =
            "Video/audio visitation: people directory, visit scheduling, and LiveKit access tokens.\n\n" +
            "**Typical flow**\n" +
            "1. `GET /api/inmates` and `GET /api/authorized-persons` — pick who is on the call.\n" +
            "2. `POST /api/visits` — schedule the visit; returns a **room UUID**.\n" +
            "3. `POST /api/token` — exchange `{ personId, personType, roomId }` for a LiveKit token.\n" +
            "4. The frontend connects to LiveKit with that token; recording + compositing happen automatically.",
    });

    // Pull summaries/descriptions and DTO docs from the XML comments file.
    var xml = Path.Combine(AppContext.BaseDirectory,
        $"{Assembly.GetExecutingAssembly().GetName().Name}.xml");
    if (File.Exists(xml)) c.IncludeXmlComments(xml);
});

var app = builder.Build();

// Uniform JSON 500 (parity with the Node `{ error: "internal" }`).
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    context.Response.ContentType = "application/json";
    await context.Response.WriteAsJsonAsync(new { error = "internal" });
}));

// Swagger UI at /swagger (JSON at /swagger/v1/swagger.json).
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "Communication API v1");
    c.DocumentTitle = "Communication API";
});

// Endpoints
app.MapCommunicationEndpoints();   // token-by-visit, composite-now, playback, webhooks, health
app.MapPeopleEndpoints();          // GET inmates / authorized-persons
app.MapVisitManagementEndpoints(); // POST create visit / GET all visits
app.MapAccessTokenEndpoints();     // POST /api/token (person + room -> LiveKit token)

app.Logger.LogInformation("Communication module starting (compositor: {State})",
    options.Compositor.Enabled ? $"on, {options.Compositor.Slots} slots" : "off");

app.Run();
