using System.Collections.Concurrent;
using System.Threading.Channels;
using FrogChess.Core;
using Microsoft.AspNetCore.SignalR;
using PairExchangeService.Hubs;

namespace PairExchangeService.Services;

public sealed class GameStore(ILogger<GameStore> logger, IHubContext<GameHub> hub)
{
    private readonly ConcurrentDictionary<Guid, GameRuntime> _games = [];
    private readonly TimeSpan _reconnectWindow = TimeSpan.FromSeconds(60);

    public JoinResult CreateGame(string playerName)
    {
        var gameId = Guid.NewGuid();
        var playerId = Guid.NewGuid();
        var game = FrogChessGame.CreateWaiting(gameId, playerId, playerName);
        var runtime = new GameRuntime(game);

        if (!_games.TryAdd(gameId, runtime))
        {
            throw new InvalidOperationException("Could not register a new game.");
        }

        logger.LogInformation("Game {GameId} created by player {PlayerId}", gameId, playerId);
        return new JoinResult(playerId, Notify(runtime.PublishCurrent()));
    }

    public JoinResult JoinGame(Guid gameId, string playerName)
    {
        var runtime = GetRuntime(gameId);
        var playerId = Guid.NewGuid();
        var snapshot = runtime.Update(game => game.Join(playerId, playerName));

        logger.LogInformation("Player {PlayerId} joined game {GameId}", playerId, gameId);
        return new JoinResult(playerId, Notify(snapshot));
    }

    public GameSnapshot GetGame(Guid gameId, Guid playerToken)
    {
        var runtime = GetRuntime(gameId);
        EnsurePlayer(runtime, playerToken);
        return runtime.Game.Snapshot();
    }

    public GameSnapshot RemoveInitialFrog(Guid gameId, Guid playerToken, Position position)
    {
        var runtime = GetRuntime(gameId);
        EnsurePlayer(runtime, playerToken);
        logger.LogInformation("Player {PlayerId} removes frog at {Row}:{Col} in game {GameId}", playerToken, position.Row, position.Col, gameId);
        return Notify(runtime.Update(game => game.RemoveInitialFrog(playerToken, position)));
    }

    public GameSnapshot ApplyJump(Guid gameId, Guid playerToken, IReadOnlyList<Position> path)
    {
        var runtime = GetRuntime(gameId);
        EnsurePlayer(runtime, playerToken);
        logger.LogInformation("Player {PlayerId} submits jump with {Steps} step(s) in game {GameId}", playerToken, Math.Max(0, path.Count - 1), gameId);
        return Notify(runtime.Update(game => game.ApplyJump(playerToken, path)));
    }

    public GameSnapshot Pass(Guid gameId, Guid playerToken)
    {
        var runtime = GetRuntime(gameId);
        EnsurePlayer(runtime, playerToken);
        logger.LogInformation("Player {PlayerId} passes in game {GameId}", playerToken, gameId);
        return Notify(runtime.Update(game => game.Pass(playerToken)));
    }

    public GameSnapshot RegisterConnection(Guid gameId, Guid playerToken)
    {
        var runtime = GetRuntime(gameId);
        EnsurePlayer(runtime, playerToken);
        return Notify(runtime.Update(game => game.MarkConnected(playerToken)));
    }

    public GameSnapshot RegisterDisconnection(Guid gameId, Guid playerToken)
    {
        var runtime = GetRuntime(gameId);
        EnsurePlayer(runtime, playerToken);
        var snapshot = runtime.Update(game => game.MarkDisconnected(playerToken, DateTimeOffset.UtcNow));
        logger.LogInformation("Player {PlayerId} disconnected from game {GameId}", playerToken, gameId);
        _ = CompleteForfeitLater(gameId, playerToken, snapshot.Version);
        return Notify(snapshot);
    }

    public GameSubscription Subscribe(Guid gameId, Guid playerToken)
    {
        var runtime = GetRuntime(gameId);
        EnsurePlayer(runtime, playerToken);

        var subscription = runtime.Subscribe();
        Notify(runtime.Update(game => game.MarkConnected(playerToken)));

        return new GameSubscription(
            subscription.Reader,
            () =>
            {
                subscription.Dispose();
                RegisterDisconnection(gameId, playerToken);
            });
    }

    private async Task CompleteForfeitLater(Guid gameId, Guid playerToken, long disconnectVersion)
    {
        await Task.Delay(_reconnectWindow);

        if (!_games.TryGetValue(gameId, out var runtime))
        {
            return;
        }

        var changed = false;
        var snapshot = runtime.Update(game =>
        {
            var result = game.ForfeitIfStillDisconnected(playerToken, _reconnectWindow, DateTimeOffset.UtcNow);
            changed = result.Changed;
            return result.Snapshot;
        }, publishWhenUnchanged: false);

        if (changed)
        {
            logger.LogInformation("Game {GameId} finished by reconnect timeout after version {Version}", gameId, disconnectVersion);
            runtime.Publish(snapshot);
            Notify(snapshot);
        }
    }

    private GameRuntime GetRuntime(Guid gameId)
    {
        if (!_games.TryGetValue(gameId, out var runtime))
        {
            throw new KeyNotFoundException("Game was not found.");
        }

        return runtime;
    }

    private static void EnsurePlayer(GameRuntime runtime, Guid playerToken)
    {
        if (!runtime.Game.HasPlayer(playerToken))
        {
            throw new UnauthorizedAccessException("Player token does not belong to this game.");
        }
    }

    private GameSnapshot Notify(GameSnapshot snapshot)
    {
        _ = hub.Clients.Group(GameHub.GroupName(snapshot.Id)).SendAsync("GameUpdated", snapshot);
        return snapshot;
    }
}

public sealed record JoinResult(Guid PlayerToken, GameSnapshot Game);

public sealed record GameSubscription(ChannelReader<GameSnapshot> Reader, Action OnClosed) : IDisposable
{
    public void Dispose() => OnClosed();
}

public sealed class GameRuntime(FrogChessGame game)
{
    private readonly object _subscribersGate = new();
    private readonly List<Channel<GameSnapshot>> _subscribers = [];

    public FrogChessGame Game { get; } = game;

    public GameSnapshot Update(Func<FrogChessGame, GameSnapshot> action, bool publishWhenUnchanged = true)
    {
        var before = Game.Version;
        var snapshot = action(Game);

        if (publishWhenUnchanged || snapshot.Version != before)
        {
            Publish(snapshot);
        }

        return snapshot;
    }

    public GameSnapshot PublishCurrent()
    {
        var snapshot = Game.Snapshot();
        Publish(snapshot);
        return snapshot;
    }

    public void Publish(GameSnapshot snapshot)
    {
        lock (_subscribersGate)
        {
            for (var i = _subscribers.Count - 1; i >= 0; i--)
            {
                if (!_subscribers[i].Writer.TryWrite(snapshot))
                {
                    _subscribers.RemoveAt(i);
                }
            }
        }
    }

    public RuntimeSubscription Subscribe()
    {
        var channel = Channel.CreateUnbounded<GameSnapshot>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        lock (_subscribersGate)
        {
            _subscribers.Add(channel);
        }

        channel.Writer.TryWrite(Game.Snapshot());

        return new RuntimeSubscription(channel.Reader, () =>
        {
            lock (_subscribersGate)
            {
                _subscribers.Remove(channel);
            }

            channel.Writer.TryComplete();
        });
    }
}

public sealed record RuntimeSubscription(ChannelReader<GameSnapshot> Reader, Action OnDispose) : IDisposable
{
    public void Dispose() => OnDispose.Invoke();
}
