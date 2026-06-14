using FrogChess.Core;
using Microsoft.AspNetCore.SignalR;
using PairExchangeService.Services;

namespace PairExchangeService.Hubs;

public sealed class GameHub(GameStore store, ILogger<GameHub> logger) : Hub
{
    public static string GroupName(Guid gameId) => $"game:{gameId}";

    public override async Task OnConnectedAsync()
    {
        if (!TryReadIdentity(out var gameId, out var playerToken))
        {
            Context.Abort();
            return;
        }

        try
        {
            var snapshot = store.RegisterConnection(gameId, playerToken);
            Context.Items["gameId"] = gameId;
            Context.Items["playerToken"] = playerToken;

            await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(gameId));
            await Clients.Caller.SendAsync("GameUpdated", snapshot);
            logger.LogInformation("SignalR connection {ConnectionId} watches game {GameId}", Context.ConnectionId, gameId);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or UnauthorizedAccessException or GameRuleException)
        {
            logger.LogWarning(ex, "SignalR connection rejected for game {GameId}", gameId);
            Context.Abort();
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.TryGetValue("gameId", out var gameValue) &&
            Context.Items.TryGetValue("playerToken", out var tokenValue) &&
            gameValue is Guid gameId &&
            tokenValue is Guid playerToken)
        {
            store.RegisterDisconnection(gameId, playerToken);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(gameId));
        }

        await base.OnDisconnectedAsync(exception);
    }

    private bool TryReadIdentity(out Guid gameId, out Guid playerToken)
    {
        gameId = Guid.Empty;
        playerToken = Guid.Empty;
        var query = Context.GetHttpContext()?.Request.Query;
        return Guid.TryParse(query?["gameId"], out gameId) &&
               Guid.TryParse(query?["playerToken"], out playerToken);
    }
}
