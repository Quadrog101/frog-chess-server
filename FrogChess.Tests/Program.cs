using FrogChess.Core;

var tests = new (string Name, Action Body)[]
{
    ("Starting board generation", StartingBoardGeneration),
    ("Initial frog removal rules", InitialFrogRemovalRules),
    ("Jump validation", JumpValidation),
    ("Swamp mechanics", SwampMechanics),
    ("Automatic pass and game end", AutomaticPassAndGameEnd),
    ("Concurrent moves do not corrupt state", ConcurrentMovesDoNotCorruptState)
};

var failed = 0;

foreach (var test in tests)
{
    try
    {
        test.Body();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {test.Name}");
        Console.WriteLine(ex.Message);
    }
}

if (failed > 0)
{
    Console.WriteLine($"{failed} test(s) failed.");
    Environment.Exit(1);
}

Console.WriteLine($"{tests.Length} test(s) passed.");

static void StartingBoardGeneration()
{
    var p1 = Guid.NewGuid();
    var p2 = Guid.NewGuid();

    var first = FrogChessGame.GenerateStartingBoard(p1, p2, new Random(10));
    var second = FrogChessGame.GenerateStartingBoard(p1, p2, new Random(11));

    AssertEqual(36, first.Count, "All 36 pond cells must be occupied.");
    AssertEqual(36, first.Select(frog => frog.Position).Distinct().Count(), "No repeated cells are allowed.");
    AssertEqual(18, first.Count(frog => frog.OwnerId == p1 && frog.Color == FrogColor.Green), "Player one must have 18 green frogs.");
    AssertEqual(18, first.Count(frog => frog.OwnerId == p2 && frog.Color == FrogColor.Orange), "Player two must have 18 orange frogs.");
    AssertTrue(first.All(frog => frog.Position.IsPond), "Starting frogs must be placed only on the 6x6 pond cells.");

    var firstSignature = string.Join("|", first.OrderBy(f => f.Position.Row).ThenBy(f => f.Position.Col).Select(f => $"{f.Position.Row}:{f.Position.Col}:{f.OwnerId}"));
    var secondSignature = string.Join("|", second.OrderBy(f => f.Position.Row).ThenBy(f => f.Position.Col).Select(f => $"{f.Position.Row}:{f.Position.Col}:{f.OwnerId}"));
    AssertTrue(firstSignature != secondSignature, "Different random seeds should produce different layouts.");
}

static void InitialFrogRemovalRules()
{
    var ids = TestIds.Create();
    var game = Game(ids, [
        Frog(ids.P1, 3, 3),
        Frog(ids.P2, 3, 4),
        Frog(ids.P2, 1, 1)
    ], ready: false);

    var afterRemoval = game.RemoveInitialFrog(ids.P1, new Position(1, 1));
    AssertTrue(afterRemoval.PlayerOne.HasRemovedInitialFrog, "Initial removal flag must be set.");
    AssertEqual(2, afterRemoval.Board.Count, "Exactly one frog should be removed.");
    ExpectRule(() => game.RemoveInitialFrog(ids.P1, new Position(3, 4)), "Repeated initial removal must be rejected.");

    var noRemovalGame = Game(ids, [
        Frog(ids.P1, 3, 3),
        Frog(ids.P2, 3, 4)
    ], ready: false);
    ExpectRule(() => noRemovalGame.ApplyJump(ids.P1, [new Position(3, 3), new Position(3, 5)]), "Jump before initial removal must be rejected.");
}

static void JumpValidation()
{
    var ids = TestIds.Create();

    var overOwn = Game(ids, [
        Frog(ids.P1, 3, 3),
        Frog(ids.P1, 3, 4)
    ]);
    var ownSnapshot = overOwn.ApplyJump(ids.P1, [new Position(3, 3), new Position(3, 5)]);
    AssertHasFrog(ownSnapshot, ids.P1, 3, 5, "Jump over own frog should be accepted.");
    AssertEqual(1, ownSnapshot.Board.Count, "Jumped own frog should be captured.");

    var overEnemy = Game(ids, [
        Frog(ids.P1, 3, 3),
        Frog(ids.P2, 3, 4)
    ]);
    var enemySnapshot = overEnemy.ApplyJump(ids.P1, [new Position(3, 3), new Position(3, 5)]);
    AssertHasFrog(enemySnapshot, ids.P1, 3, 5, "Jump over enemy frog should be accepted.");

    var chain = Game(ids, [
        Frog(ids.P1, 3, 1),
        Frog(ids.P2, 3, 2),
        Frog(ids.P2, 3, 4)
    ]);
    var chainSnapshot = chain.ApplyJump(ids.P1, [new Position(3, 1), new Position(3, 3), new Position(3, 5)]);
    AssertHasFrog(chainSnapshot, ids.P1, 3, 5, "Two-jump chain should finish on the final landing cell.");
    AssertEqual(1, chainSnapshot.Board.Count, "Two jumped frogs should be removed.");

    ExpectRule(() => Game(ids, [
        Frog(ids.P1, 3, 3),
        Frog(ids.P2, 4, 3)
    ]).ApplyJump(ids.P1, [new Position(3, 3), new Position(5, 4)]), "Non-straight jump must be rejected.");

    ExpectRule(() => Game(ids, [
        Frog(ids.P1, 3, 3),
        Frog(ids.P2, 3, 4),
        Frog(ids.P1, 3, 5)
    ]).ApplyJump(ids.P1, [new Position(3, 3), new Position(3, 5)]), "Landing on occupied cell must be rejected.");

    ExpectRule(() => Game(ids, [
        Frog(ids.P1, 3, 1),
        Frog(ids.P2, 3, 2)
    ]).ApplyJump(ids.P1, [new Position(3, 1), new Position(3, 6)]), "Jump over several cells must be rejected.");

    ExpectRule(() => Game(ids, [
        Frog(ids.P1, 3, 3),
        Frog(ids.P2, 3, 4)
    ], turn: ids.P2).ApplyJump(ids.P1, [new Position(3, 3), new Position(3, 5)]), "Move outside player's turn must be rejected.");
}

static void SwampMechanics()
{
    var ids = TestIds.Create();

    var intoSwamp = Game(ids, [
        Frog(ids.P1, 2, 1),
        Frog(ids.P2, 1, 1)
    ]);
    var swampSnapshot = intoSwamp.ApplyJump(ids.P1, [new Position(2, 1), new Position(0, 1)]);
    AssertTrue(swampSnapshot.Board.All(frog => frog.OwnerId != ids.P1), "Frog ending its move in the swamp must be removed.");

    var outOfSwamp = Game(ids, [
        Frog(ids.P1, 2, 1),
        Frog(ids.P2, 1, 1),
        Frog(ids.P2, 1, 2)
    ]);
    var outSnapshot = outOfSwamp.ApplyJump(ids.P1, [new Position(2, 1), new Position(0, 1), new Position(2, 3)]);
    AssertHasFrog(outSnapshot, ids.P1, 2, 3, "Frog jumping out of swamp back to pond must stay on the board.");
}

static void AutomaticPassAndGameEnd()
{
    var ids = TestIds.Create();

    var passGame = Game(ids, [
        Frog(ids.P1, 3, 1),
        Frog(ids.P2, 3, 2),
        Frog(ids.P1, 3, 4)
    ]);
    var passSnapshot = passGame.ApplyJump(ids.P1, [new Position(3, 1), new Position(3, 3)]);
    AssertEqual(GameStatus.Active, passSnapshot.Status, "Game should remain active if only one player cannot move.");
    AssertEqual(ids.P1, passSnapshot.TurnPlayerId, "Turn should return to player one after player two is auto-passed.");
    AssertEqual(1, passSnapshot.ConsecutivePasses, "Exactly one automatic pass should be recorded.");

    var endGame = Game(ids, [
        Frog(ids.P1, 3, 1),
        Frog(ids.P2, 3, 2)
    ]);
    var endSnapshot = endGame.ApplyJump(ids.P1, [new Position(3, 1), new Position(3, 3)]);
    AssertEqual(GameStatus.Finished, endSnapshot.Status, "Game should finish when both players cannot jump.");
    AssertEqual(ids.P1, endSnapshot.WinnerPlayerId, "Winner must be the last player who jumped.");
}

static void ConcurrentMovesDoNotCorruptState()
{
    var ids = TestIds.Create();
    var game = Game(ids, [
        Frog(ids.P1, 3, 1),
        Frog(ids.P2, 3, 2),
        Frog(ids.P1, 4, 1),
        Frog(ids.P2, 4, 2)
    ]);

    var attempts = new[]
    {
        Task.Run(() => Try(() => game.ApplyJump(ids.P1, [new Position(3, 1), new Position(3, 3)]))),
        Task.Run(() => Try(() => game.ApplyJump(ids.P1, [new Position(4, 1), new Position(4, 3)])))
    };

    Task.WaitAll(attempts);

    var successes = attempts.Count(task => task.Result);
    var snapshot = game.Snapshot();
    AssertEqual(1, successes, "Only one of two simultaneous moves for the same turn may be applied.");
    AssertEqual(snapshot.Board.Count, snapshot.Board.Select(frog => frog.Position).Distinct().Count(), "Concurrent moves must not create duplicate occupied cells.");
    AssertEqual(3, snapshot.Board.Count, "Exactly one frog should be captured by the accepted move.");
}

static FrogChessGame Game(TestIds ids, IEnumerable<FrogOnBoard> board, Guid? turn = null, bool ready = true) =>
    FrogChessGame.CreateStarted(ids.Game, ids.P1, "Green", ids.P2, "Orange", board, turn ?? ids.P1, ready);

static FrogOnBoard Frog(Guid ownerId, int row, int col) =>
    new(Guid.NewGuid(), ownerId, ownerId == CurrentIds.Value.P1 ? FrogColor.Green : FrogColor.Orange, new Position(row, col));

static bool Try(Action action)
{
    try
    {
        action();
        return true;
    }
    catch (GameRuleException)
    {
        return false;
    }
}

static void ExpectRule(Action action, string message)
{
    try
    {
        action();
    }
    catch (GameRuleException)
    {
        return;
    }

    throw new InvalidOperationException(message);
}

static void AssertHasFrog(GameSnapshot snapshot, Guid ownerId, int row, int col, string message)
{
    AssertTrue(snapshot.Board.Any(frog => frog.OwnerId == ownerId && frog.Position == new Position(row, col)), message);
}

static void AssertTrue(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void AssertEqual<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message} Expected: {expected}; actual: {actual}.");
    }
}

readonly record struct TestIds(Guid Game, Guid P1, Guid P2)
{
    public static TestIds Create()
    {
        var ids = new TestIds(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        CurrentIds.Value = ids;
        return ids;
    }
}

static class CurrentIds
{
    public static TestIds Value { get; set; }
}
