using System.Text.Json;
using System.Text.Json.Serialization;
using FrogChess.Core;
using PairExchangeService.Hubs;
using PairExchangeService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<GameStore>();
builder.Services.AddSignalR().AddJsonProtocol(options =>
{
    options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddCors(options =>
{
    options.AddPolicy("Development", policy =>
        policy.AllowAnyOrigin()
            .AllowAnyHeader()
            .AllowAnyMethod());
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var app = builder.Build();
var eventJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
eventJson.Converters.Add(new JsonStringEnumConverter());

app.UseCors("Development");
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapHub<GameHub>("/gameHub");

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", utc = DateTimeOffset.UtcNow }));

app.MapPost("/api/games", (CreateGameRequest request, GameStore store) =>
{
    var result = store.CreateGame(request.PlayerName);
    return Results.Created($"/api/games/{result.Game.Id}", result);
});

app.MapPost("/api/games/{gameId:guid}/join", (Guid gameId, JoinGameRequest request, GameStore store) =>
    Execute(() => Results.Ok(store.JoinGame(gameId, request.PlayerName))));

app.MapGet("/api/games/{gameId:guid}", (Guid gameId, Guid playerToken, GameStore store) =>
    Execute(() => Results.Ok(store.GetGame(gameId, playerToken))));

app.MapPost("/api/games/{gameId:guid}/remove", (Guid gameId, RemoveFrogRequest request, GameStore store) =>
    Execute(() => Results.Ok(store.RemoveInitialFrog(gameId, request.PlayerToken, request.ToPosition()))));

app.MapPost("/api/games/{gameId:guid}/moves", (Guid gameId, JumpRequest request, GameStore store) =>
    Execute(() =>
    {
        var path = request.Path.Select(step => step.ToPosition()).ToArray();
        return Results.Ok(store.ApplyJump(gameId, request.PlayerToken, path));
    }));

app.MapPost("/api/games/{gameId:guid}/pass", (Guid gameId, PlayerCommandRequest request, GameStore store) =>
    Execute(() => Results.Ok(store.Pass(gameId, request.PlayerToken))));

app.MapGet("/api/games/{gameId:guid}/events", async (Guid gameId, Guid playerToken, GameStore store, HttpContext context) =>
{
    GameSubscription subscription;
    try
    {
        subscription = store.Subscribe(gameId, playerToken);
    }
    catch (Exception ex) when (ToHttpError(ex) is { } error)
    {
        context.Response.StatusCode = error.StatusCode;
        await context.Response.WriteAsJsonAsync(new { error = error.Message }, eventJson, context.RequestAborted);
        return;
    }

    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";

    await using var _ = subscription.ConfigureAsyncDispose();

    try
    {
        while (!context.RequestAborted.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            wait.CancelAfter(TimeSpan.FromSeconds(15));

            bool hasData;
            try
            {
                hasData = await subscription.Reader.WaitToReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                await context.Response.WriteAsync(": ping\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                continue;
            }

            if (!hasData)
            {
                break;
            }

            while (subscription.Reader.TryRead(out var snapshot))
            {
                var json = JsonSerializer.Serialize(snapshot, eventJson);
                await context.Response.WriteAsync($"event: state\ndata: {json}\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }
    }
    catch (OperationCanceledException)
    {
        // Browser closed the EventSource connection.
    }
});

app.Run();

static IResult Execute(Func<IResult> action)
{
    try
    {
        return action();
    }
    catch (Exception ex) when (ToHttpError(ex) is { } error)
    {
        return Results.Json(new { error = error.Message }, statusCode: error.StatusCode);
    }
}

static HttpError? ToHttpError(Exception ex) =>
    ex switch
    {
        KeyNotFoundException => new(404, ex.Message),
        UnauthorizedAccessException => new(403, ex.Message),
        GameRuleException => new(409, ex.Message),
        ArgumentException => new(400, ex.Message),
        _ => null
    };

record HttpError(int StatusCode, string Message);
record CreateGameRequest(string PlayerName);
record JoinGameRequest(string PlayerName);
record PlayerCommandRequest(Guid PlayerToken);
record RemoveFrogRequest(Guid PlayerToken, int Row, int Col)
{
    public Position ToPosition() => new(Row, Col);
}

record JumpRequest(Guid PlayerToken, PositionDto[] Path);
record PositionDto(int Row, int Col)
{
    public Position ToPosition() => new(Row, Col);
}

static class DisposableExtensions
{
    public static AsyncDisposableAction ConfigureAsyncDispose(this IDisposable disposable) =>
        new(disposable.Dispose);
}

readonly struct AsyncDisposableAction(Action dispose) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        dispose();
        return ValueTask.CompletedTask;
    }
}
