const lastSessionKey = "frog-chess:last-session";
const state = {
  token: null,
  game: null,
  source: null,
  connection: null,
  pollTimer: null,
  path: [],
  legalHints: [],
  connected: false
};

const $ = (selector) => document.querySelector(selector);
const params = new URLSearchParams(location.search);
const invitedGameId = params.get("game");

restoreSession();
wireUi();
render();

function wireUi() {
  if (invitedGameId && !state.game) {
    $("#gameId").value = invitedGameId;
    $("#joinGame").textContent = "Присоединиться";
  }

  $("#createGame").addEventListener("click", async () => {
    await enterGame("create");
  });

  $("#lobbyForm").addEventListener("submit", async (event) => {
    event.preventDefault();
    await enterGame("join");
  });

  $("#copyInvite").addEventListener("click", async () => {
    await copyText(inviteUrl());
    $("#copyInvite").textContent = "Скопировано";
    setTimeout(() => $("#copyInvite").textContent = "Копировать", 1400);
  });

  $("#copyGameId").addEventListener("click", async () => {
    await copyText(state.game.id);
    $("#copyGameId").textContent = "Скопировано";
    setTimeout(() => $("#copyGameId").textContent = "Game ID", 1400);
  });

  $("#sendJump").addEventListener("click", async () => {
    if (state.path.length < 2) return;
    await command(`/api/games/${state.game.id}/moves`, { playerToken: state.token, path: state.path });
  });

  $("#clearPath").addEventListener("click", () => {
    state.path = [];
    state.legalHints = [];
    render();
  });

  $("#passTurn").addEventListener("click", async () => {
    await command(`/api/games/${state.game.id}/pass`, { playerToken: state.token });
  });

  $("#leaveSession").addEventListener("click", () => {
    closeEvents();
    if (state.game) {
      localStorage.removeItem(sessionKey(state.game.id));
    }
    localStorage.removeItem(lastSessionKey);
    state.token = null;
    state.game = null;
    state.path = [];
    state.legalHints = [];
    state.connected = false;
    history.replaceState({}, "", location.pathname);
    render();
  });

  if (state.game && state.token) {
    connectEvents();
  }
}

async function enterGame(mode) {
  clearError();
  if (!$("#playerName").reportValidity()) return;

  const playerName = $("#playerName").value.trim();
  const gameId = $("#gameId").value.trim();
  if (mode === "join" && !gameId) {
    showError("Введите Game ID или нажмите «Создать игру».");
    return;
  }

  try {
    const result = mode === "create"
      ? await api("/api/games", { method: "POST", body: { playerName } })
      : await api(`/api/games/${gameId}/join`, { method: "POST", body: { playerName } });

    state.token = result.playerToken;
    setGame(result.game);
    rememberSession();
    history.replaceState({}, "", `${location.pathname}?game=${result.game.id}`);
    connectEvents();
  } catch (error) {
    showError(error.message);
  }
}

async function command(url, body) {
  clearError();
  try {
    const game = await api(url, { method: "POST", body });
    setGame(game);
  } catch (error) {
    showError(error.message);
  }
}

async function api(url, options = {}) {
  const response = await fetch(url, {
    method: options.method || "GET",
    headers: { "Content-Type": "application/json" },
    body: options.body ? JSON.stringify(options.body) : undefined
  });

  if (!response.ok) {
    const payload = await response.json().catch(() => ({}));
    const error = new Error(payload.error || `HTTP ${response.status}`);
    error.status = response.status;
    throw error;
  }

  return response.json();
}

function connectEvents() {
  if (!state.game || !state.token) return;
  closeEvents();

  startPolling();

  if (!window.signalR) {
    return;
  }

  const gameId = encodeURIComponent(state.game.id);
  const playerToken = encodeURIComponent(state.token);
  state.connection = new signalR.HubConnectionBuilder()
    .withUrl(`/gameHub?gameId=${gameId}&playerToken=${playerToken}`)
    .withAutomaticReconnect()
    .build();

  state.connection.on("GameUpdated", (game) => {
    state.connected = true;
    setGame(game, false);
  });
  state.connection.onreconnecting(() => {
    renderFacts();
  });
  state.connection.onreconnected(() => {
    state.connected = true;
    renderFacts();
  });
  state.connection.onclose(() => {
    renderFacts();
  });
  state.connection.start()
    .then(() => {
      state.connected = true;
      renderFacts();
    })
    .catch(() => {
      state.connection = null;
      renderFacts();
    });
}

function startPolling() {
  if (state.pollTimer) {
    clearInterval(state.pollTimer);
  }

  state.pollTimer = setInterval(async () => {
    if (!state.game || !state.token) return;

    try {
      const game = await api(`/api/games/${state.game.id}?playerToken=${state.token}`);
      state.connected = true;
      setGame(game, false);
    } catch (error) {
      if (error.status === 403 || error.status === 404) {
        clearStoredSession();
        state.token = null;
        state.game = null;
        state.path = [];
        state.legalHints = [];
        state.connected = false;
        closeEvents();
        render();
        showError("Эта партия уже не существует. Создайте новую игру.");
        return;
      }

      state.connected = false;
      renderFacts();
    }
  }, 1000);

  state.connected = true;
  renderFacts();
}

function closeEvents() {
  if (state.pollTimer) {
    clearInterval(state.pollTimer);
    state.pollTimer = null;
  }

  if (state.connection) {
    state.connection.stop();
    state.connection = null;
  }

  if (state.source) {
    state.source.close();
    state.source = null;
  }
}

function setGame(game, shouldSave = true) {
  const previousVersion = state.game?.version;
  state.game = game;
  if (previousVersion !== game.version) {
    state.path = [];
    state.legalHints = [];
  }
  if (shouldSave) rememberSession();
  render();
}

function render() {
  $("#lobby").classList.toggle("hidden", Boolean(state.game));
  $("#table").classList.toggle("hidden", !state.game);
  renderFacts();
  renderInvite();
  renderPlayers();
  renderBoard();
  renderEvents();
  renderCommands();
}

function renderFacts() {
  const game = state.game;
  if (!game) return;

  $("#gameIdText").textContent = game.id;
  $("#meText").textContent = myPlayer()?.name || "-";
  $("#connectionText").textContent = state.connected ? "online" : "переподключение";

  if (game.status === "WaitingForOpponent") {
    $("#gameStateTitle").textContent = "Ожидание";
    $("#turnTitle").textContent = "Ждем второго игрока";
    $("#hint").textContent = "Отправьте ссылку сопернику.";
    $("#modePill").textContent = "Лобби";
    return;
  }

  if (game.status === "Finished") {
    const winner = playerById(game.winnerPlayerId);
    $("#gameStateTitle").textContent = "Финиш";
    $("#turnTitle").textContent = winner ? `Победил ${winner.name}` : "Игра завершена";
    $("#hint").textContent = "Можно начать новую партию с главного экрана.";
    $("#modePill").textContent = "Конец";
    return;
  }

  const me = myPlayer();
  const current = playerById(game.turnPlayerId);
  const isMyTurn = game.turnPlayerId === state.token;

  $("#gameStateTitle").textContent = "Игра идет";
  $("#turnTitle").textContent = isMyTurn ? "Ваш ход" : `Ходит ${current?.name || "соперник"}`;

  if (!isMyTurn) {
    $("#hint").textContent = "Доска обновится сама после хода соперника.";
    $("#modePill").textContent = "Ожидание";
  } else if (!me?.hasRemovedInitialFrog) {
    $("#hint").textContent = "Сначала уберите любую лягушку с доски.";
    $("#modePill").textContent = "Удаление";
  } else if (!clientHasLegalJump(state.token)) {
    $("#hint").textContent = "Прыжков нет, можно пасовать.";
    $("#modePill").textContent = "Пас";
  } else {
    $("#hint").textContent = "Выберите свою лягушку и клетку приземления.";
    $("#modePill").textContent = "Прыжок";
  }
}

function renderInvite() {
  const game = state.game;
  if (!game) return;

  $("#inviteBox").classList.toggle("hidden", game.status !== "WaitingForOpponent");
  $("#inviteLink").value = inviteUrl();

  const local = ["localhost", "127.0.0.1", "::1"].includes(location.hostname);
  $("#shareWarning").classList.toggle("hidden", !local);
  $("#shareWarning").textContent = local
    ? "Эта ссылка локальная. Для друга из другого города откройте игру через публичный tunnel URL и скопируйте ссылку там."
    : "";
}

function renderPlayers() {
  const players = [state.game?.playerOne, state.game?.playerTwo].filter(Boolean);
  $("#players").innerHTML = players.map((player) => `
    <article class="player ${state.game.turnPlayerId === player.id ? "active" : ""} ${player.isConnected ? "" : "offline"}">
      <strong>${escapeHtml(player.name)} ${player.id === state.token ? "(вы)" : ""}</strong>
      <p>${player.color === "Green" ? "зеленые" : "оранжевые"} · ${player.isConnected ? "online" : "offline"}</p>
    </article>
  `).join("");
}

function renderBoard() {
  const board = $("#board");
  const game = state.game;
  const frogs = new Map((game?.board || []).map((frog) => [key(frog.position.row, frog.position.col), frog]));
  const cells = [];
  const hints = new Set(state.legalHints.map((point) => key(point.row, point.col)));
  const removable = game?.status === "Active" && game.turnPlayerId === state.token && !myPlayer()?.hasRemovedInitialFrog;

  for (let row = 0; row < 8; row++) {
    for (let col = 0; col < 8; col++) {
      const frog = frogs.get(key(row, col));
      const inPath = state.path.some((point) => point.row === row && point.col === col);
      const selected = state.path[0]?.row === row && state.path[0]?.col === col;
      const swamp = row === 0 || row === 7 || col === 0 || col === 7;
      const canRemove = removable && frog;

      cells.push(`
        <button class="cell ${swamp ? "swamp" : "pond"} ${inPath ? "path" : ""} ${selected ? "selected" : ""} ${hints.has(key(row, col)) ? "hint" : ""} ${canRemove ? "removable" : ""}"
                data-row="${row}" data-col="${col}" type="button">
          ${frog ? `<span class="frog ${frog.color.toLowerCase()} ${frog.ownerId === state.token ? "mine" : ""}">${frog.color === "Green" ? "G" : "O"}</span>` : ""}
        </button>
      `);
    }
  }

  board.innerHTML = cells.join("");
  board.querySelectorAll(".cell").forEach((cell) => {
    cell.addEventListener("click", () => handleCellClick(Number(cell.dataset.row), Number(cell.dataset.col)));
  });

  $("#pathText").textContent = state.path.length
    ? state.path.map((point) => `${point.row}:${point.col}`).join(" -> ")
    : "";
}

function renderEvents() {
  const events = [...(state.game?.events || [])].reverse().slice(0, 10);
  $("#events").innerHTML = events.map((event) => `
    <article class="event">
      <strong>${event.type}</strong>
      <p>${escapeHtml(event.text)}</p>
    </article>
  `).join("");
}

function renderCommands() {
  const game = state.game;
  const me = myPlayer();
  const isMyTurn = game?.status === "Active" && game.turnPlayerId === state.token;
  const hasLegalJump = clientHasLegalJump(state.token);
  const canJump = Boolean(isMyTurn && me?.hasRemovedInitialFrog && state.path.length >= 2);
  const canClear = Boolean(isMyTurn && state.path.length > 0);
  const canPass = Boolean(isMyTurn && me?.hasRemovedInitialFrog && !hasLegalJump);

  $("#sendJump").disabled = !canJump;
  $("#clearPath").disabled = !canClear;
  $("#passTurn").disabled = !canPass;
}

async function handleCellClick(row, col) {
  const game = state.game;
  if (!game || game.status !== "Active" || game.turnPlayerId !== state.token) return;

  clearError();
  const me = myPlayer();
  const frog = frogAt(row, col);

  try {
    if (!me.hasRemovedInitialFrog) {
      if (!frog) return;
      await command(`/api/games/${game.id}/remove`, { playerToken: state.token, row, col });
      return;
    }

    if (!state.path.length) {
      if (!frog || frog.ownerId !== state.token) return;
      state.path = [{ row, col }];
      state.legalHints = legalLandingsFrom(row, col, boardAfterPath());
      render();
      return;
    }

    const start = state.path[0];
    if (start.row === row && start.col === col) {
      state.path = [];
      state.legalHints = [];
      render();
      return;
    }

    if (frog || !state.legalHints.some((point) => point.row === row && point.col === col)) return;
    state.path.push({ row, col });
    state.legalHints = legalLandingsFrom(row, col, boardAfterPath());
    render();
  } catch (error) {
    showError(error.message);
  }
}

function boardAfterPath() {
  const board = new Map((state.game?.board || []).map((frog) => [key(frog.position.row, frog.position.col), { ...frog }]));
  if (state.path.length < 2) return board;

  const mover = board.get(key(state.path[0].row, state.path[0].col));
  board.delete(key(state.path[0].row, state.path[0].col));

  for (let i = 1; i < state.path.length; i++) {
    const from = state.path[i - 1];
    const to = state.path[i];
    const middle = { row: (from.row + to.row) / 2, col: (from.col + to.col) / 2 };
    board.delete(key(middle.row, middle.col));
  }

  const last = state.path[state.path.length - 1];
  if (mover && !isSwamp(last.row, last.col)) {
    board.set(key(last.row, last.col), { ...mover, position: last });
  }

  return board;
}

function legalLandingsFrom(row, col, board) {
  const directions = [
    [-1, -1], [-1, 0], [-1, 1],
    [0, -1], [0, 1],
    [1, -1], [1, 0], [1, 1]
  ];

  return directions
    .map(([dr, dc]) => ({
      middle: { row: row + dr, col: col + dc },
      landing: { row: row + dr * 2, col: col + dc * 2 }
    }))
    .filter(({ middle, landing }) =>
      onBoard(landing.row, landing.col) &&
      board.has(key(middle.row, middle.col)) &&
      !board.has(key(landing.row, landing.col)))
    .map(({ landing }) => landing);
}

function clientHasLegalJump(playerId) {
  if (!state.game || !playerId) return false;
  const board = new Map(state.game.board.map((frog) => [key(frog.position.row, frog.position.col), frog]));
  return state.game.board
    .filter((frog) => frog.ownerId === playerId)
    .some((frog) => legalLandingsFrom(frog.position.row, frog.position.col, board).length > 0);
}

function myPlayer() {
  return playerById(state.token);
}

function playerById(id) {
  if (!id || !state.game) return null;
  return [state.game.playerOne, state.game.playerTwo].find((player) => player?.id === id) || null;
}

function frogAt(row, col) {
  return (state.game?.board || []).find((frog) => frog.position.row === row && frog.position.col === col) || null;
}

function onBoard(row, col) {
  return row >= 0 && row < 8 && col >= 0 && col < 8;
}

function isSwamp(row, col) {
  return row === 0 || row === 7 || col === 0 || col === 7;
}

function key(row, col) {
  return `${row}:${col}`;
}

function inviteUrl() {
  if (!state.game) return "";
  return `${location.origin}${location.pathname}?game=${state.game.id}`;
}

function sessionKey(gameId) {
  return `frog-chess:session:${gameId}`;
}

function rememberSession() {
  if (!state.game || !state.token) return;
  const session = { token: state.token, gameId: state.game.id, game: state.game };
  localStorage.setItem(sessionKey(state.game.id), JSON.stringify(session));
  localStorage.setItem(lastSessionKey, JSON.stringify({ gameId: state.game.id }));
}

function clearStoredSession() {
  if (state.game) {
    localStorage.removeItem(sessionKey(state.game.id));
  }
  localStorage.removeItem(lastSessionKey);
}

function restoreSession() {
  const targetGameId = invitedGameId || JSON.parse(localStorage.getItem(lastSessionKey) || "null")?.gameId;
  if (!targetGameId) return;

  const saved = JSON.parse(localStorage.getItem(sessionKey(targetGameId)) || "null");
  if (!saved) return;

  state.token = saved.token;
  state.game = saved.game;
}

async function copyText(text) {
  if (navigator.clipboard) {
    await navigator.clipboard.writeText(text);
    return;
  }

  const input = document.createElement("input");
  input.value = text;
  document.body.appendChild(input);
  input.select();
  document.execCommand("copy");
  input.remove();
}

function showError(message) {
  $("#error").textContent = message;
  $("#lobbyError").textContent = message;
}

function clearError() {
  $("#error").textContent = "";
  $("#lobbyError").textContent = "";
}

function escapeHtml(value) {
  return String(value).replace(/[&<>"']/g, (char) => ({
    "&": "&amp;",
    "<": "&lt;",
    ">": "&gt;",
    '"': "&quot;",
    "'": "&#039;"
  }[char]));
}
