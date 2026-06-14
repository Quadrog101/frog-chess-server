namespace FrogChess.Core;

public enum FrogColor
{
    Green,
    Orange
}

public enum GameStatus
{
    WaitingForOpponent,
    Active,
    Finished
}

public enum GameEventType
{
    Created,
    Joined,
    Started,
    RemovedFrog,
    Jumped,
    Passed,
    Finished,
    Disconnected,
    Reconnected
}

public readonly record struct Position(int Row, int Col)
{
    public const int BoardSize = 8;
    public const int PondMin = 1;
    public const int PondMax = 6;

    public bool IsOnBoard => Row >= 0 && Row < BoardSize && Col >= 0 && Col < BoardSize;
    public bool IsPond => Row is >= PondMin and <= PondMax && Col is >= PondMin and <= PondMax;
    public bool IsSwamp => IsOnBoard && !IsPond;

    public static Position Midpoint(Position from, Position to) =>
        new((from.Row + to.Row) / 2, (from.Col + to.Col) / 2);
}

public sealed record FrogOnBoard(Guid Id, Guid OwnerId, FrogColor Color, Position Position);
public sealed record PlayerSnapshot(
    Guid Id,
    string Name,
    FrogColor Color,
    bool HasRemovedInitialFrog,
    bool HasJumped,
    bool IsConnected,
    DateTimeOffset? DisconnectedAt);

public sealed record GameEvent(long Index, GameEventType Type, string Text, DateTimeOffset CreatedAt);

public sealed record GameSnapshot(
    Guid Id,
    GameStatus Status,
    PlayerSnapshot PlayerOne,
    PlayerSnapshot? PlayerTwo,
    Guid? TurnPlayerId,
    Guid? WinnerPlayerId,
    Guid? LastJumperPlayerId,
    int ConsecutivePasses,
    long Version,
    IReadOnlyList<FrogOnBoard> Board,
    IReadOnlyList<GameEvent> Events);

public sealed class GameRuleException(string message) : InvalidOperationException(message);

public sealed class FrogChessGame
{
    private readonly object _gate = new();
    private readonly Dictionary<Position, FrogOnBoard> _board = [];
    private readonly List<GameEvent> _events = [];
    private readonly GamePlayer _playerOne;
    private GamePlayer? _playerTwo;
    private long _eventIndex;

    private FrogChessGame(Guid id, Guid playerOneId, string playerOneName)
    {
        Id = id;
        _playerOne = new GamePlayer(playerOneId, NormalizeName(playerOneName), FrogColor.Green);
        TurnPlayerId = playerOneId;
        AddEvent(GameEventType.Created, $"Game created by {_playerOne.Name}.");
    }

    public Guid Id { get; }
    public GameStatus Status { get; private set; } = GameStatus.WaitingForOpponent;
    public Guid? TurnPlayerId { get; private set; }
    public Guid? WinnerPlayerId { get; private set; }
    public Guid? LastJumperPlayerId { get; private set; }
    public int ConsecutivePasses { get; private set; }
    public long Version { get; private set; }

    public static FrogChessGame CreateWaiting(Guid gameId, Guid playerOneId, string playerOneName) =>
        new(gameId, playerOneId, playerOneName);

    public static FrogChessGame CreateStarted(
        Guid gameId,
        Guid playerOneId,
        string playerOneName,
        Guid playerTwoId,
        string playerTwoName,
        IEnumerable<FrogOnBoard> board,
        Guid? turnPlayerId = null,
        bool playersReadyToJump = true)
    {
        var game = new FrogChessGame(gameId, playerOneId, playerOneName);
        game._playerTwo = new GamePlayer(playerTwoId, NormalizeName(playerTwoName), FrogColor.Orange)
        {
            HasRemovedInitialFrog = playersReadyToJump
        };
        game._playerOne.HasRemovedInitialFrog = playersReadyToJump;
        game.Status = GameStatus.Active;
        game.TurnPlayerId = turnPlayerId ?? playerOneId;
        game.ReplaceBoard(board);
        game.AddEvent(GameEventType.Started, "Game started from provided board.");
        game.Version++;
        return game;
    }

    public static IReadOnlyList<FrogOnBoard> GenerateStartingBoard(Guid playerOneId, Guid playerTwoId, Random? random = null)
    {
        random ??= Random.Shared;

        var cells = Enumerable.Range(Position.PondMin, Position.PondMax)
            .SelectMany(row => Enumerable.Range(Position.PondMin, Position.PondMax), (row, col) => new Position(row, col))
            .ToArray();

        Shuffle(cells, random);

        return cells.Select((position, index) =>
        {
            var ownerId = index < 18 ? playerOneId : playerTwoId;
            var color = index < 18 ? FrogColor.Green : FrogColor.Orange;
            return new FrogOnBoard(Guid.NewGuid(), ownerId, color, position);
        }).ToArray();
    }

    public GameSnapshot Join(Guid playerTwoId, string playerTwoName, Random? random = null)
    {
        lock (_gate)
        {
            if (_playerOne.Id == playerTwoId)
            {
                return SnapshotNoLock();
            }

            if (_playerTwo is not null)
            {
                throw new GameRuleException("Game already has two players.");
            }

            _playerTwo = new GamePlayer(playerTwoId, NormalizeName(playerTwoName), FrogColor.Orange);
            ReplaceBoard(GenerateStartingBoard(_playerOne.Id, _playerTwo.Id, random));
            Status = GameStatus.Active;
            TurnPlayerId = _playerOne.Id;
            ConsecutivePasses = 0;
            AddEvent(GameEventType.Joined, $"{_playerTwo.Name} joined the game.");
            AddEvent(GameEventType.Started, "Server generated the starting board.");
            Version++;
            return SnapshotNoLock();
        }
    }

    public GameSnapshot RemoveInitialFrog(Guid playerId, Position position)
    {
        lock (_gate)
        {
            EnsureActiveTurn(playerId);
            var player = GetPlayer(playerId);

            if (player.HasJumped)
            {
                throw new GameRuleException("Initial removal is not allowed after the first jump.");
            }

            if (player.HasRemovedInitialFrog)
            {
                throw new GameRuleException("Initial removal was already used.");
            }

            if (!_board.Remove(position, out var removed))
            {
                throw new GameRuleException("There is no frog on the selected cell.");
            }

            player.HasRemovedInitialFrog = true;
            AddEvent(GameEventType.RemovedFrog, $"{player.Name} removed a {removed.Color.ToString().ToLowerInvariant()} frog at {Format(position)}.");
            Version++;
            ResolveAutomaticPassesNoLock();
            return SnapshotNoLock();
        }
    }

    public GameSnapshot ApplyJump(Guid playerId, IReadOnlyList<Position> path)
    {
        lock (_gate)
        {
            EnsureActiveTurn(playerId);
            var player = GetPlayer(playerId);

            if (!player.HasRemovedInitialFrog)
            {
                throw new GameRuleException("The player must remove one frog before the first jump.");
            }

            if (path.Count < 2)
            {
                throw new GameRuleException("A jump path must contain a start cell and at least one landing cell.");
            }

            if (!_board.TryGetValue(path[0], out var mover))
            {
                throw new GameRuleException("The start cell does not contain a frog.");
            }

            if (mover.OwnerId != playerId)
            {
                throw new GameRuleException("A player can move only their own frogs.");
            }

            var workingBoard = new Dictionary<Position, FrogOnBoard>(_board);
            workingBoard.Remove(path[0]);
            var current = path[0];
            var captured = new List<FrogOnBoard>();

            foreach (var landing in path.Skip(1))
            {
                var jumpedPosition = ValidateJumpStep(current, landing, workingBoard);
                captured.Add(workingBoard[jumpedPosition]);
                workingBoard.Remove(jumpedPosition);
                current = landing;
            }

            if (!current.IsSwamp)
            {
                workingBoard[current] = mover with { Position = current };
            }

            ReplaceBoard(workingBoard.Values);
            player.HasRemovedInitialFrog = true;
            player.HasJumped = true;
            LastJumperPlayerId = playerId;
            ConsecutivePasses = 0;
            TurnPlayerId = OpponentOf(playerId).Id;

            var swampText = current.IsSwamp ? " The moving frog ended in the swamp and was removed." : "";
            AddEvent(
                GameEventType.Jumped,
                $"{player.Name} jumped from {Format(path[0])} to {Format(current)} and captured {captured.Count} frog(s).{swampText}");

            Version++;
            ResolveAutomaticPassesNoLock();
            return SnapshotNoLock();
        }
    }

    public GameSnapshot Pass(Guid playerId)
    {
        lock (_gate)
        {
            EnsureActiveTurn(playerId);
            var player = GetPlayer(playerId);

            if (!player.HasRemovedInitialFrog)
            {
                throw new GameRuleException("The player must remove one frog before passing.");
            }

            if (HasAnyLegalJumpNoLock(playerId))
            {
                throw new GameRuleException("Pass is allowed only when the player has no legal jumps.");
            }

            RegisterPassNoLock(player, automatic: false);
            ResolveAutomaticPassesNoLock();
            return SnapshotNoLock();
        }
    }

    public GameSnapshot MarkConnected(Guid playerId)
    {
        lock (_gate)
        {
            var player = GetPlayer(playerId);
            if (!player.IsConnected)
            {
                player.IsConnected = true;
                player.DisconnectedAt = null;
                AddEvent(GameEventType.Reconnected, $"{player.Name} reconnected.");
                Version++;
            }

            return SnapshotNoLock();
        }
    }

    public GameSnapshot MarkDisconnected(Guid playerId, DateTimeOffset at)
    {
        lock (_gate)
        {
            var player = GetPlayer(playerId);
            if (player.IsConnected)
            {
                player.IsConnected = false;
                player.DisconnectedAt = at;
                AddEvent(GameEventType.Disconnected, $"{player.Name} disconnected.");
                Version++;
            }

            return SnapshotNoLock();
        }
    }

    public (bool Changed, GameSnapshot Snapshot) ForfeitIfStillDisconnected(Guid playerId, TimeSpan reconnectWindow, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (Status == GameStatus.Finished)
            {
                return (false, SnapshotNoLock());
            }

            var player = GetPlayer(playerId);
            if (player.IsConnected || player.DisconnectedAt is null || now - player.DisconnectedAt < reconnectWindow)
            {
                return (false, SnapshotNoLock());
            }

            var winner = OpponentOf(playerId);
            Status = GameStatus.Finished;
            WinnerPlayerId = winner.Id;
            TurnPlayerId = null;
            AddEvent(GameEventType.Finished, $"{winner.Name} wins because {player.Name} did not reconnect in time.");
            Version++;
            return (true, SnapshotNoLock());
        }
    }

    public bool HasPlayer(Guid playerId)
    {
        lock (_gate)
        {
            return _playerOne.Id == playerId || _playerTwo?.Id == playerId;
        }
    }

    public bool HasAnyLegalJump(Guid playerId)
    {
        lock (_gate)
        {
            return HasAnyLegalJumpNoLock(playerId);
        }
    }

    public GameSnapshot Snapshot()
    {
        lock (_gate)
        {
            return SnapshotNoLock();
        }
    }

    private void ResolveAutomaticPassesNoLock()
    {
        var guard = 0;

        while (Status == GameStatus.Active && TurnPlayerId is not null && guard++ < 4)
        {
            var player = GetPlayer(TurnPlayerId.Value);

            if (!player.HasRemovedInitialFrog || HasAnyLegalJumpNoLock(player.Id))
            {
                return;
            }

            RegisterPassNoLock(player, automatic: true);
        }
    }

    private void RegisterPassNoLock(GamePlayer player, bool automatic)
    {
        ConsecutivePasses++;
        AddEvent(
            GameEventType.Passed,
            automatic
                ? $"{player.Name} has no legal jumps. Server passed the turn automatically."
                : $"{player.Name} passed the turn.");

        if (ConsecutivePasses >= 2)
        {
            Status = GameStatus.Finished;
            WinnerPlayerId = LastJumperPlayerId;
            TurnPlayerId = null;
            var winner = WinnerPlayerId is null ? "No winner" : GetPlayer(WinnerPlayerId.Value).Name;
            AddEvent(GameEventType.Finished, $"Game finished. Winner: {winner}.");
            Version++;
            return;
        }

        TurnPlayerId = OpponentOf(player.Id).Id;
        Version++;
    }

    private Position ValidateJumpStep(Position from, Position landing, Dictionary<Position, FrogOnBoard> board)
    {
        if (!from.IsOnBoard || !landing.IsOnBoard)
        {
            throw new GameRuleException("Jump coordinates must stay inside the 8x8 board.");
        }

        var rowDelta = landing.Row - from.Row;
        var colDelta = landing.Col - from.Col;
        var rowAbs = Math.Abs(rowDelta);
        var colAbs = Math.Abs(colDelta);
        var straight = rowAbs == 0 || colAbs == 0 || rowAbs == colAbs;

        if (!straight || Math.Max(rowAbs, colAbs) != 2)
        {
            throw new GameRuleException("A jump must move exactly two cells in a straight line.");
        }

        if (board.ContainsKey(landing))
        {
            throw new GameRuleException("A frog cannot land on an occupied cell.");
        }

        var jumpedPosition = Position.Midpoint(from, landing);
        if (!board.ContainsKey(jumpedPosition))
        {
            throw new GameRuleException("A jump must go over exactly one occupied adjacent cell.");
        }

        return jumpedPosition;
    }

    private bool HasAnyLegalJumpNoLock(Guid playerId)
    {
        return _board.Values
            .Where(frog => frog.OwnerId == playerId)
            .Any(frog => Directions.Any(direction =>
            {
                var landing = new Position(frog.Position.Row + direction.Row * 2, frog.Position.Col + direction.Col * 2);
                var jumped = new Position(frog.Position.Row + direction.Row, frog.Position.Col + direction.Col);
                return landing.IsOnBoard && !_board.ContainsKey(landing) && _board.ContainsKey(jumped);
            }));
    }

    private void EnsureActiveTurn(Guid playerId)
    {
        if (Status != GameStatus.Active)
        {
            throw new GameRuleException("Game is not active.");
        }

        if (TurnPlayerId != playerId)
        {
            throw new GameRuleException("It is another player's turn.");
        }
    }

    private GamePlayer GetPlayer(Guid playerId)
    {
        if (_playerOne.Id == playerId)
        {
            return _playerOne;
        }

        if (_playerTwo?.Id == playerId)
        {
            return _playerTwo;
        }

        throw new GameRuleException("Unknown player.");
    }

    private GamePlayer OpponentOf(Guid playerId)
    {
        if (_playerTwo is null)
        {
            throw new GameRuleException("The second player has not joined yet.");
        }

        return _playerOne.Id == playerId ? _playerTwo : _playerOne;
    }

    private void ReplaceBoard(IEnumerable<FrogOnBoard> frogs)
    {
        _board.Clear();
        foreach (var frog in frogs)
        {
            if (!frog.Position.IsOnBoard)
            {
                throw new GameRuleException("A frog cannot be placed outside the board.");
            }

            if (!_board.TryAdd(frog.Position, frog))
            {
                throw new GameRuleException("Two frogs cannot occupy the same cell.");
            }
        }
    }

    private GameSnapshot SnapshotNoLock() =>
        new(
            Id,
            Status,
            _playerOne.ToSnapshot(),
            _playerTwo?.ToSnapshot(),
            TurnPlayerId,
            WinnerPlayerId,
            LastJumperPlayerId,
            ConsecutivePasses,
            Version,
            _board.Values.OrderBy(frog => frog.Position.Row).ThenBy(frog => frog.Position.Col).ToArray(),
            _events.OrderBy(evt => evt.Index).ToArray());

    private void AddEvent(GameEventType type, string text) =>
        _events.Add(new GameEvent(++_eventIndex, type, text, DateTimeOffset.UtcNow));

    private static void Shuffle<T>(IList<T> values, Random random)
    {
        for (var i = values.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }

    private static string NormalizeName(string name) =>
        string.IsNullOrWhiteSpace(name) ? $"Player {Random.Shared.Next(100, 999)}" : name.Trim()[..Math.Min(name.Trim().Length, 24)];

    private static string Format(Position position) => $"r{position.Row}:c{position.Col}";

    private static readonly Position[] Directions =
    [
        new(-1, -1),
        new(-1, 0),
        new(-1, 1),
        new(0, -1),
        new(0, 1),
        new(1, -1),
        new(1, 0),
        new(1, 1)
    ];

    private sealed class GamePlayer(Guid id, string name, FrogColor color)
    {
        public Guid Id { get; } = id;
        public string Name { get; } = name;
        public FrogColor Color { get; } = color;
        public bool HasRemovedInitialFrog { get; set; }
        public bool HasJumped { get; set; }
        public bool IsConnected { get; set; } = true;
        public DateTimeOffset? DisconnectedAt { get; set; }

        public PlayerSnapshot ToSnapshot() =>
            new(Id, Name, Color, HasRemovedInitialFrog, HasJumped, IsConnected, DisconnectedAt);
    }
}
