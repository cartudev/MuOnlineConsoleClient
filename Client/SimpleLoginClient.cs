using System.Buffers;
using System.Text;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.Network.Packets;
using MUnique.OpenMU.Network.Packets.ClientToServer; // Potrzebne dla PacketBuilder
using MUnique.OpenMU.Network.Packets.ConnectServer;
using MUnique.OpenMU.Network.SimpleModulus;
using MUnique.OpenMU.Network.Xor;
using MuOnlineConsole.Configuration;
using MuOnlineConsole.Core.Models;
using MuOnlineConsole.Core.Utilities;
using MuOnlineConsole.GUI.ViewModels; // Dodano using dla ViewModelu
using MuOnlineConsole.Networking;
using MuOnlineConsole.Networking.PacketHandling;
using MuOnlineConsole.Networking.Services;
using MUnique.OpenMU.Network; // Dla IConnection

// Upewnij się, że ta przestrzeń nazw jest poprawna i zawiera definicje enumów
namespace MuOnlineConsole.Client
{
    public sealed class SimpleLoginClient : IAsyncDisposable
    {
        private static readonly SimpleModulusKeys EncryptKeys = PipelinedSimpleModulusEncryptor.DefaultClientKey;
        private static readonly SimpleModulusKeys DecryptKeys = PipelinedSimpleModulusDecryptor.DefaultClientKey;
        private static readonly byte[] Xor3Keys = DefaultKeys.Xor3Keys;

        private readonly ILogger<SimpleLoginClient> _logger;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ConnectionManager _connectionManager;
        private readonly LoginService _loginService;
        private readonly CharacterService _characterService;
        private readonly ConnectServerService _connectServerService;
        private readonly PacketRouter _packetRouter;
        private readonly MuOnlineSettings _settings;
        private readonly CharacterState _characterState;
        private readonly ScopeManager _scopeManager;
        private readonly MainWindowViewModel _viewModel;

        private ClientConnectionState _currentState = ClientConnectionState.Initial;
        private List<ServerInfo> _serverList = new();
        private List<(string Name, CharacterClassNumber Class)>? _pendingCharacterSelection = null;
        private bool _isWalking = false;
        private CancellationTokenSource? _farmCts;
        private CancellationTokenSource? _cancellationTokenSource;
        private readonly Dictionary<byte, byte> _serverDirectionMap;

        public MainWindowViewModel ViewModel => _viewModel;
        public bool IsInGame => _characterState.IsInGame;
        public ushort GetCharacterId() => _characterState.Id;
        public string GetCharacterName() => _characterState.Name;
        public bool IsConnected => _connectionManager.IsConnected;
        public bool LastPickupSucceeded { get; set; } = false;
        public bool PickupHandled { get; set; } = false;


        public SimpleLoginClient(ILoggerFactory loggerFactory, MuOnlineSettings settings, MainWindowViewModel viewModel, CharacterState characterState, ScopeManager scopeManager)
        {
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<SimpleLoginClient>();
            _settings = settings;
            _viewModel = viewModel;
            _characterState = characterState;
            _scopeManager = scopeManager;

            var clientVersionBytes = Encoding.ASCII.GetBytes(settings.ClientVersion);
            var clientSerialBytes = Encoding.ASCII.GetBytes(settings.ClientSerial);
            // Odczytaj enum z przestrzeni nazw MuOnlineConsole.Client
            var targetVersion = System.Enum.Parse<TargetProtocolVersion>(settings.ProtocolVersion, ignoreCase: true);

            // Inicjalizacja serwisów i routera
            _connectionManager = new ConnectionManager(loggerFactory, EncryptKeys, DecryptKeys);
            _loginService = new LoginService(_connectionManager, _loggerFactory.CreateLogger<LoginService>(), clientVersionBytes, clientSerialBytes, Xor3Keys);
            _characterService = new CharacterService(_connectionManager, _loggerFactory.CreateLogger<CharacterService>());
            _connectServerService = new ConnectServerService(_connectionManager, _loggerFactory.CreateLogger<ConnectServerService>());

            // Przekaż 'this', aby handlery miały dostęp do ViewModelu i innych metod klienta
            _packetRouter = new PacketRouter(loggerFactory, _characterService, _loginService, targetVersion, this, _characterState, _scopeManager, _settings);

            _serverDirectionMap = settings.DirectionMap;

            _viewModel.UpdateConnectionState(_currentState);
        }

        public async Task RunAsync()
        {
            _viewModel.AddLogMessage("🚀 Starting client execution (GUI Mode)...", LogLevel.Information);
            StartFileCommandWatcher();
            _cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = _cancellationTokenSource.Token;

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken); // Czekaj na anulowanie
            }
            catch (OperationCanceledException)
            {
                _viewModel.AddLogMessage("🛑 Main execution loop cancelled.", LogLevel.Information);
            }
            catch (Exception ex)
            {
                _viewModel.AddLogMessage($"💥 Unexpected error in main execution loop: {ex.Message}", LogLevel.Error);
                _logger.LogError(ex, "💥 Unexpected error in main execution loop.");
            }
            finally
            {
                _viewModel.AddLogMessage("Shutting down client...", LogLevel.Information);
                if (_cancellationTokenSource != null && !_cancellationTokenSource.IsCancellationRequested)
                {
                    _cancellationTokenSource.Cancel();
                }
            }
        }

        public async Task ConnectToConnectServerAsync()
        {
            if (_connectionManager.IsConnected)
            {
                _viewModel.AddLogMessage("🔌 Already connected. Disconnect first.", LogLevel.Warning);
                return;
            }

            var cancellationToken = _cancellationTokenSource?.Token ?? CancellationToken.None;
            if (cancellationToken.IsCancellationRequested)
            {
                _viewModel.AddLogMessage("🚫 Connection attempt cancelled before starting.", LogLevel.Warning);
                return;
            }

            _currentState = ClientConnectionState.ConnectingToConnectServer;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AddLogMessage($"🔌 Attempting connection to Connect Server {_settings.ConnectServerHost}:{_settings.ConnectServerPort}...", LogLevel.Information);
            _packetRouter.SetRoutingMode(true);

            if (await _connectionManager.ConnectAsync(_settings.ConnectServerHost, _settings.ConnectServerPort, false, cancellationToken))
            {
                var csConnection = _connectionManager.Connection;
                if (csConnection != null)
                {
                    // NAJPIERW ustaw stan i zaktualizuj UI
                    _currentState = ClientConnectionState.ConnectedToConnectServer;
                    _viewModel.UpdateConnectionState(_currentState);
                    _viewModel.AddLogMessage("✅ Successfully connected to Connect Server. Listener starting...", LogLevel.Information); // Zmień trochę log

                    // Następnie zasubskrybuj eventy
                    csConnection.PacketReceived += HandlePacketAsync;
                    csConnection.Disconnected += HandleDisconnectAsync;

                    // Na końcu uruchom nasłuchiwanie
                    _connectionManager.StartReceiving(cancellationToken);

                    // NIE wywołuj tutaj RequestServerList
                }
                else
                {
                    _viewModel.AddLogMessage("❌ Connection to CS succeeded but connection object is null.", LogLevel.Error);
                    _currentState = ClientConnectionState.Disconnected;
                    _viewModel.UpdateConnectionState(_currentState);
                    _cancellationTokenSource?.Cancel();
                }
            }
            else
            {
                _viewModel.AddLogMessage("❌ Connection to Connect Server failed.", LogLevel.Error);
                _currentState = ClientConnectionState.Disconnected;
                _viewModel.UpdateConnectionState(_currentState);
                _cancellationTokenSource?.Cancel();
            }
        }

        public void StoreServerList(List<ServerInfo> servers)
        {
            _serverList = servers;
            _currentState = ClientConnectionState.ReceivedServerList;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.DisplayServerList(servers);
            _viewModel.AddLogMessage($"📝 Server list received with {servers.Count} servers. Select a server in the UI.", LogLevel.Information);
        }

        public async Task HandleServerSelectionAsync(ushort serverId)
        {
            if (_currentState != ClientConnectionState.ReceivedServerList)
            {
                _viewModel.AddLogMessage($"⚠️ Cannot select server {serverId}, not in the correct state ({_currentState}).", LogLevel.Warning);
                return;
            }

            _viewModel.AddLogMessage($"👉 Requesting connection details for Server ID {serverId}...", LogLevel.Information);
            _currentState = ClientConnectionState.RequestingConnectionInfo;
            _viewModel.UpdateConnectionState(_currentState);
            await _connectServerService.RequestConnectionInfoAsync(serverId);
        }

        public async void SwitchToGameServer(string host, int port)
        {
            if (_currentState != ClientConnectionState.RequestingConnectionInfo && _currentState != ClientConnectionState.ReceivedConnectionInfo)
            {
                _viewModel.AddLogMessage($"⚠️ Received game server info {host}:{port} in unexpected state ({_currentState}). Ignoring.", LogLevel.Warning);
                return;
            }
            _currentState = ClientConnectionState.ReceivedConnectionInfo;
            _viewModel.UpdateConnectionState(_currentState);

            _viewModel.AddLogMessage("🔌 Disconnecting from Connect Server...", LogLevel.Information);

            var oldConnection = _connectionManager.Connection;
            if (oldConnection != null)
            {
                try { oldConnection.PacketReceived -= HandlePacketAsync; } catch { /* Ignore */ }
                try { oldConnection.Disconnected -= HandleDisconnectAsync; } catch { /* Ignore */ }
            }

            await _connectionManager.DisconnectAsync();

            _viewModel.AddLogMessage($"🔌 Connecting to Game Server {host}:{port}...", LogLevel.Information);
            _currentState = ClientConnectionState.ConnectingToGameServer;
            _viewModel.UpdateConnectionState(_currentState);
            _packetRouter.SetRoutingMode(false);

            if (await _connectionManager.ConnectAsync(host, port, true, _cancellationTokenSource?.Token ?? default))
            {
                var newConnection = _connectionManager.Connection;
                if (newConnection != null)
                {
                    newConnection.PacketReceived += HandlePacketAsync;
                    newConnection.Disconnected += HandleDisconnectAsync;
                    _connectionManager.StartReceiving(_cancellationTokenSource?.Token ?? default);
                    // ---> POPRAWKA STANU TUTAJ <---
                    _currentState = ClientConnectionState.ConnectedToGameServer; // Ustaw stan Connected, czekaj na F1 00
                    _viewModel.UpdateConnectionState(_currentState);
                    _viewModel.AddLogMessage("✅ Connected to Game Server. Waiting for welcome packet...", LogLevel.Information);
                    // NIE wywołuj SendLoginRequest tutaj
                }
                else
                {
                    _viewModel.AddLogMessage("❌ Connection to GS succeeded but connection object is null.", LogLevel.Error);
                    _currentState = ClientConnectionState.Disconnected;
                    _viewModel.UpdateConnectionState(_currentState);
                    _cancellationTokenSource?.Cancel();
                }
            }
            else
            {
                _viewModel.AddLogMessage($"❌ Connection to Game Server {host}:{port} failed.", LogLevel.Error);
                _currentState = ClientConnectionState.Disconnected;
                _viewModel.UpdateConnectionState(_currentState);
                _cancellationTokenSource?.Cancel();
            }
        }

        public void SendLoginRequest()
        {
            if (_currentState != ClientConnectionState.ConnectedToGameServer)
            {
                _viewModel.AddLogMessage($"⚠️ Cannot send login request, not connected to Game Server or in wrong state ({_currentState}).", LogLevel.Warning);
                return;
            }
            _currentState = ClientConnectionState.Authenticating;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AddLogMessage("🔑 Sending Login Request...", LogLevel.Information);
            Task.Run(() => _loginService.SendLoginRequestAsync(_settings.Username, _settings.Password));
        }

        public Task SelectCharacterInteractivelyAsync(List<(string Name, CharacterClassNumber Class)> characters)
        {
            if (characters.Count == 0)
            {
                _viewModel.AddLogMessage("⚠️ No characters available on the account.", LogLevel.Warning);
                return Task.CompletedTask;
            }
            _pendingCharacterSelection = characters;
            _viewModel.DisplayCharacterList(characters);
            _viewModel.AddLogMessage("🧍 Character list received. Select a character in the UI.", LogLevel.Information);
            _currentState = ClientConnectionState.ConnectedToGameServer;
            _viewModel.UpdateConnectionState(_currentState);
            return Task.CompletedTask;
        }

        public async Task HandleSelectCharacterCommandAsync(string characterName) // Zmieniono typ argumentu
        {
            if (_currentState != ClientConnectionState.ConnectedToGameServer)
            {
                _viewModel.AddLogMessage($"Cannot select character, invalid state: {_currentState}", LogLevel.Warning);
                return;
            }

            // Znajdź klasę postaci na podstawie nazwy
            CharacterClassNumber selectedClass = CharacterClassNumber.DarkWizard;
            if (_pendingCharacterSelection != null)
            {
                var found = _pendingCharacterSelection.FirstOrDefault(c => c.Name.Equals(characterName, StringComparison.OrdinalIgnoreCase));
                if (found != default) selectedClass = found.Class;
                else
                {
                    _viewModel.AddLogMessage($"Character '{characterName}' not found in the list.", LogLevel.Warning);
                    return; // Nie kontynuuj, jeśli postać nie istnieje na liście
                }
            }
            else
            {
                _viewModel.AddLogMessage("Character list not available for validation.", LogLevel.Warning);
                // Można kontynuować bez walidacji klasy lub przerwać
                // return;
            }

            _logger.LogInformation("🎯 Handling character selection command: {Name} ({Class})", characterName, CharacterClassDatabase.GetClassName(selectedClass));

            _characterState.Name = characterName;
            _characterState.Class = selectedClass;

            _currentState = ClientConnectionState.SelectingCharacter;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AddLogMessage($"⏳ Selecting character: {characterName}...", LogLevel.Information);

            await _characterService.SelectCharacterAsync(characterName);
            _pendingCharacterSelection = null; // Wyczyść listę po próbie wyboru
        }

        public Task RequestServerList()
        {
            // Zmieniony warunek:
            if (_currentState != ClientConnectionState.ConnectedToConnectServer)
            {
                _viewModel.AddLogMessage($"⚠️ Cannot request server list, state is {_currentState} (Expected: ConnectedToConnectServer).", LogLevel.Warning);
                return Task.CompletedTask;
            }

            _viewModel.AddLogMessage("Requesting server list...", LogLevel.Information);
            _currentState = ClientConnectionState.RequestingServerList; // Ustaw stan PRZED wysłaniem żądania
            _viewModel.UpdateConnectionState(_currentState);
            return _connectServerService.RequestServerListAsync(); // Wyślij żądanie
        }

        /// <summary>
        /// Processes commands received from the UI (ViewModel). Made public for ViewModel access.
        /// </summary>
        public async Task ProcessCommandAsync(string commandLine)
        {
            _viewModel.AddLogMessage($"Processing UI command: {commandLine}", LogLevel.Debug);
            var parts = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return;

            var command = parts[0].ToLowerInvariant();
            var args = parts.Skip(1).ToArray();

            // General commands handled by ViewModel/UI directly
            if (command == "exit" || command == "help" || command == "clearlog")
            {
                _viewModel.AddLogMessage($"Command '{command}' handled by UI.", LogLevel.Debug);
                return;
            }

            // Scriptable entry point: connect to the Connect Server without clicking the UI.
            if (command == "cs")
            {
                await ConnectToConnectServerAsync();
                return;
            }

            // Route command based on current state
            if (_currentState >= ClientConnectionState.ConnectedToGameServer && _currentState != ClientConnectionState.Disconnected) // Stany od ConnectedToGameServer wzwyż
            {
                // Sprawdź, czy to nie jest komenda CS wpisana w stanie GS
                if (command == "connect" || command == "refresh")
                {
                    _viewModel.AddLogMessage($"Command '{command}' is not valid in state {_currentState}.", LogLevel.Warning);
                    return;
                }
                await HandleGameServerCommandInternalAsync(command, args);
            }
            else if (_currentState == ClientConnectionState.ReceivedServerList || _currentState == ClientConnectionState.ConnectedToConnectServer)
            {
                await HandleConnectServerCommandInternalAsync(command, args);
            }
            else
            {
                _viewModel.AddLogMessage($"Cannot process command '{command}' in state {_currentState}.", LogLevel.Warning);
            }
        }

        // Internal handlers remain private
        private async Task HandleGameServerCommandInternalAsync(string command, string[] args)
        {
            switch (command)
            {
                case "move": await HandleMoveCommandAsync(args); break;
                case "walkto": await HandleWalkToCommandAsync(args); break;
                case "walk": await HandleWalkCommandAsync(args); break;
                case "pickup": await HandlePickupCommandAsync(args); break;
                case "monsters": ListNearbyMonsters(); break;
                case "state": LogCurrentState(); break;
                case "farm": StartFarm(); break;
                case "stopfarm": StopFarm(); break;
                case "attack": await HandleAttackCommandAsync(args); break;
                case "say": await HandleSayCommandAsync(args); break;
                case "whisper": await HandleWhisperCommandAsync(args); break;
                case "talk": await HandleTalkCommandAsync(args); break;
                case "skill": await HandleSkillCommandAsync(args); break;
                case "skillnear": await HandleSkillNearCommandAsync(args); break;
                case "select": // DODAJ TEN CASE
                    if (_currentState == ClientConnectionState.ConnectedToGameServer) // Sprawdź, czy jesteśmy w stanie wyboru postaci
                    {
                        // Wywołaj metodę obsługi z argumentami (nazwą postaci)
                        // W tym przypadku argumenty pochodzą z tekstu, więc łączymy je z powrotem
                        if (args.Length >= 1)
                        {
                            string characterNameFromCommand = string.Join(" ", args); // Połącz, jeśli nazwa ma spacje
                            await HandleSelectCharacterCommandAsync(characterNameFromCommand);
                        }
                        else
                        {
                            _viewModel.AddLogMessage("Usage: select <Character Name>", LogLevel.Warning);
                        }
                    }
                    else
                    {
                        _viewModel.AddLogMessage("Cannot select character in the current state.", LogLevel.Warning);
                    }
                    break;
                default: _viewModel.AddLogMessage($"❓ Unknown game command: {command}", LogLevel.Warning); break;
            }
        }

        private async Task HandleConnectServerCommandInternalAsync(string command, string[] args)
        {
            switch (command)
            {
                case "connect":
                    if (args.Length == 1 && ushort.TryParse(args[0], out ushort serverId)) await HandleServerSelectionAsync(serverId);
                    else _viewModel.AddLogMessage("Usage: connect <ServerID>", LogLevel.Warning);
                    break;
                case "refresh": await RequestServerList(); break;
                default: _viewModel.AddLogMessage($"❓ Unknown CS command or invalid state: {command}", LogLevel.Warning); break;
            }
        }

        private async Task HandleMoveCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot move - not in game.", LogLevel.Warning); return; }
            if (_isWalking) { _viewModel.AddLogMessage("🚶 Cannot move - already walking.", LogLevel.Warning); return; }
            if (args.Length == 2 && byte.TryParse(args[0], out byte x) && byte.TryParse(args[1], out byte y))
            {
                await _characterService.SendInstantMoveRequestAsync(x, y);
            }
            else { _viewModel.AddLogMessage("Usage: move <X> <Y>", LogLevel.Warning); }
        }

        private async Task HandleWalkToCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot walk - not in game.", LogLevel.Warning); return; }
            if (_isWalking) { _viewModel.AddLogMessage("🚶 Cannot walk - already walking.", LogLevel.Warning); return; }
            if (args.Length == 2 && byte.TryParse(args[0], out byte targetX) && byte.TryParse(args[1], out byte targetY))
            {
                byte startX = _characterState.PositionX;
                byte startY = _characterState.PositionY;

                var terrain = GetTerrain();
                if (terrain != null)
                {
                    var astarPath = PathFinder.FindPath(terrain, startX, startY, targetX, targetY);
                    if (astarPath is { Count: 0 })
                    {
                        _viewModel.AddLogMessage("🚶 Already at location.", LogLevel.Information);
                        return;
                    }

                    if (astarPath != null)
                    {
                        _viewModel.AddLogMessage($"🧭 A* path: {astarPath.Count} steps ({startX},{startY}) -> ({targetX},{targetY}).", LogLevel.Information);
                        await WalkPathAsync(targetX, targetY);
                        return;
                    }

                    _viewModel.AddLogMessage("🧭 No A* path found to that cell; falling back to straight line.", LogLevel.Warning);
                }

                var generatedPath = GenerateSimplePathTowards(startX, startY, targetX, targetY);
                if (generatedPath.Length > 0)
                {
                    _viewModel.AddLogMessage($"🚶 Walking from ({startX},{startY}) towards ({targetX},{targetY})...", LogLevel.Information);
                    await StartWalkSequenceAsync(generatedPath, targetX, targetY);
                }
                else { _viewModel.AddLogMessage("🚶 Already at location or no path.", LogLevel.Information); }
            }
            else { _viewModel.AddLogMessage("Usage: walkto <X> <Y>", LogLevel.Warning); }
        }

        private TerrainMap? _terrain;
        private int _terrainMapId = -1;

        private TerrainMap? GetTerrain()
        {
            if (_terrainMapId == _characterState.MapId && _terrain != null)
            {
                return _terrain;
            }

            string mapsDirectory = Path.Combine(AppContext.BaseDirectory, "maps");
            string terrainFile = Path.Combine(mapsDirectory, $"{_characterState.MapId}.att");
            _terrain = TerrainMap.TryLoad(terrainFile);
            _terrainMapId = _characterState.MapId;

            if (_terrain == null)
            {
                _logger.LogWarning("No terrain map found at {Path}; A* navigation disabled for this map.", terrainFile);
            }

            return _terrain;
        }

        private async Task WalkPathAsync(byte targetX, byte targetY)
        {
            var terrain = GetTerrain();
            if (terrain == null)
            {
                return;
            }

            _isWalking = true;
            var blockedMoves = new HashSet<(int X, int Y, byte Direction)>();
            var blockedCells = new HashSet<(int X, int Y)>();
            var failures = new Dictionary<(int X, int Y), int>();
            var started = DateTime.UtcNow;
            const int maxChunk = 10;

            try
            {
                for (int iteration = 0; iteration < 500; iteration++)
                {
                    if ((DateTime.UtcNow - started).TotalSeconds > 120)
                    {
                        _viewModel.AddLogMessage("🧭 Walk timeout; stopping.", LogLevel.Warning);
                        break;
                    }

                    int startX = _characterState.PositionX;
                    int startY = _characterState.PositionY;

                    if (startX == targetX && startY == targetY)
                    {
                        _viewModel.AddLogMessage($"🧭 Arrived at ({targetX},{targetY}).", LogLevel.Information);
                        break;
                    }

                    var path = PathFinder.FindPath(terrain, startX, startY, targetX, targetY, blockedMoves, blockedCells);
                    if (path == null)
                    {
                        _viewModel.AddLogMessage("🧭 No path available; stopping.", LogLevel.Warning);
                        break;
                    }

                    if (path.Count == 0)
                    {
                        break;
                    }

                    bool moved = false;

                    // Try a large chunk first; on rejection narrow it down.
                    foreach (int chunkSize in new[] { maxChunk, 4, 1 })
                    {
                        int chunk = Math.Min(chunkSize, path.Count);
                        var directions = path.Take(chunk).Select(TranslateDirection).ToArray();
                        await _characterService.SendWalkRequestAsync((byte)startX, (byte)startY, directions);

                        // Let the server apply the steps at normal walking speed.
                        await Task.Delay(250 + (chunk * 350));

                        if (_characterState.PositionX != startX || _characterState.PositionY != startY)
                        {
                            moved = true;
                            break;
                        }

                        if (chunk == 1)
                        {
                            var (dx, dy) = DirectionOffsets[path[0]];
                            var destination = (X: startX + dx, Y: startY + dy);
                            failures[destination] = failures.GetValueOrDefault(destination) + 1;
                            _logger.LogWarning("🧭 Step blocked at ({X},{Y}) dir {Dir}; re-routing (cell failures: {Count}).",
                                startX, startY, path[0], failures[destination]);

                            if (failures[destination] >= 2)
                            {
                                blockedCells.Add(destination);
                            }
                        }
                    }

                    if (!moved)
                    {
                        continue;
                    }
                }
            }
            finally
            {
                _isWalking = false;
            }
        }

        private static readonly (int Dx, int Dy)[] DirectionOffsets =
        {
            (-1, 0), (-1, 1), (0, 1), (1, 1), (1, 0), (1, -1), (0, -1), (-1, -1),
        };

        private async Task HandleWalkCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot walk - not in game.", LogLevel.Warning); return; }
            if (_isWalking) { _viewModel.AddLogMessage("🚶 Cannot walk - already walking.", LogLevel.Warning); return; }
            if (args.Length > 0)
            {
                var directions = args.Select(p => byte.TryParse(p, out byte dir) && dir <= 7 ? (byte?)dir : null).Where(d => d.HasValue).Select(d => d.Value).ToArray();
                if (directions.Length > 0)
                {
                    await StartWalkSequenceAsync(directions);
                }
                else { _viewModel.AddLogMessage("Invalid directions. Use numbers 0-7.", LogLevel.Warning); }
            }
            else { _viewModel.AddLogMessage("Usage: walk <dir1> [dir2] ... (0:W, 1:SW, 2:S, 3:SE, 4:E, 5:NE, 6:N, 7:NW)", LogLevel.Warning); }
        }

        private async Task HandlePickupCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot pickup - not in game.", LogLevel.Warning); return; }
            if (args.Length == 1)
            {
                ushort? targetItemIdRaw = null;
                string inputIdString = args[0];
                if (inputIdString.Equals("near", StringComparison.OrdinalIgnoreCase))
                {
                    targetItemIdRaw = _scopeManager.FindNearestPickupItemRawId();
                    if (!targetItemIdRaw.HasValue)
                    {
                        _viewModel.AddLogMessage("No nearby items found to pick up.", LogLevel.Information);
                        return;
                    }
                    string pickupTargetDesc = _scopeManager.TryGetScopeObjectName(targetItemIdRaw.Value, out var name) ? name : $"Item (RawID {targetItemIdRaw.Value:X4})";
                    _viewModel.AddLogMessage($"👜 Attempting to pick up nearest: {pickupTargetDesc ?? "Unknown"}...", LogLevel.Information);
                    await AttemptPickupWithRetryAsync(targetItemIdRaw.Value);
                }
                else if (ushort.TryParse(inputIdString, System.Globalization.NumberStyles.HexNumber, null, out ushort itemIdHexRaw))
                {
                    targetItemIdRaw = itemIdHexRaw;
                    _viewModel.AddLogMessage($"👜 Attempting to pick up Raw ID {targetItemIdRaw.Value:X4} (Hex)...", LogLevel.Information);
                    await SendPickupRequestAsync(targetItemIdRaw.Value);
                }
                else if (ushort.TryParse(inputIdString, out ushort itemIdDecRaw))
                {
                    targetItemIdRaw = itemIdDecRaw;
                    _viewModel.AddLogMessage($"👜 Attempting to pick up Raw ID {targetItemIdRaw.Value:X4} (Dec)...", LogLevel.Information);
                    await SendPickupRequestAsync(targetItemIdRaw.Value);
                }
                else { _viewModel.AddLogMessage($"Invalid pickup target '{inputIdString}'. Use 'near' or ID (hex/dec).", LogLevel.Warning); }
            }
            else { _viewModel.AddLogMessage("Usage: pickup <near | ItemID>", LogLevel.Warning); }
        }

        private void LogCurrentState()
        {
            _logger.LogInformation("STATE map={Map} pos=({X},{Y}) level={Level} exp={Exp}/{NextExp} hp={Hp}/{MaxHp} mp={Mp}/{MaxMp}",
                _characterState.MapId,
                _characterState.PositionX,
                _characterState.PositionY,
                _characterState.Level,
                _characterState.Experience,
                _characterState.ExperienceForNextLevel,
                _characterState.CurrentHealth,
                _characterState.MaximumHealth,
                _characterState.CurrentMana,
                _characterState.MaximumMana);
        }

        private void ListNearbyMonsters()
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot list monsters - not in game.", LogLevel.Warning); return; }
            var npcs = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Select(n => new
                {
                    n.Id,
                    n.TypeNumber,
                    n.Name,
                    n.PositionX,
                    n.PositionY,
                    Distance = Math.Sqrt(Math.Pow(n.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(n.PositionY - (int)_characterState.PositionY, 2))
                })
                .OrderBy(n => n.Distance)
                .Take(15)
                .ToList();

            if (npcs.Count == 0) { _viewModel.AddLogMessage("No NPCs/monsters in scope.", LogLevel.Information); return; }
            _viewModel.AddLogMessage($"👾 Nearby objects ({npcs.Count}) around ({_characterState.PositionX},{_characterState.PositionY}):", LogLevel.Information);
            foreach (var n in npcs)
            {
                string dist = n.Distance.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                _viewModel.AddLogMessage($"  ID {n.Id:X4} (dec {n.Id}) type {n.TypeNumber} '{n.Name}' at ({n.PositionX},{n.PositionY}) d={dist}", LogLevel.Information);
                _logger.LogInformation("MONSTER id={Id} dec={Dec} type={Type} name='{Name}' x={X} y={Y} d={D}",
                    n.Id, n.Id, n.TypeNumber, n.Name, n.PositionX, n.PositionY, dist);
            }
        }

        private async Task HandleAttackCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot attack - not in game.", LogLevel.Warning); return; }
            if (args.Length == 1 && ushort.TryParse(args[0], out ushort targetId))
            {
                byte direction = GetDirectionToTarget(targetId);
                _viewModel.AddLogMessage($"⚔️ Attacking target {targetId:X4} (dir {direction})...", LogLevel.Information);
                await _characterService.SendHitRequestAsync(targetId, 0, direction);
            }
            else { _viewModel.AddLogMessage("Usage: attack <targetId>", LogLevel.Warning); }
        }

        private async Task HandleTalkCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot talk - not in game.", LogLevel.Warning); return; }
            if (args.Length == 1 && ushort.TryParse(args[0], out ushort npcId))
            {
                await _characterService.SendTalkToNpcAsync(npcId);
            }
            else if (args.Length == 1 && args[0].Equals("near", StringComparison.OrdinalIgnoreCase))
            {
                var target = FindNearestNpc(4);
                if (target == null) { _viewModel.AddLogMessage("No NPC nearby.", LogLevel.Information); return; }
                await _characterService.SendTalkToNpcAsync(target.Id);
            }
            else
            {
                _viewModel.AddLogMessage("Usage: talk <npcId|near>", LogLevel.Warning);
            }
        }

        private async Task HandleSayCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot chat - not in game.", LogLevel.Warning); return; }
            if (args.Length == 0) { _viewModel.AddLogMessage("Usage: say <message>", LogLevel.Warning); return; }

            string message = string.Join(' ', args);
            await _characterService.SendPublicChatAsync(_characterState.Name, message);
        }

        private async Task HandleWhisperCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot chat - not in game.", LogLevel.Warning); return; }
            if (args.Length < 2) { _viewModel.AddLogMessage("Usage: whisper <player> <message>", LogLevel.Warning); return; }

            string receiver = args[0];
            string message = string.Join(' ', args.Skip(1));
            await _characterService.SendWhisperAsync(receiver, message);
        }

        private async Task HandleSkillCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot cast - not in game.", LogLevel.Warning); return; }
            if (args.Length == 2 && ushort.TryParse(args[0], out ushort skillId) && ushort.TryParse(args[1], out ushort targetId))
            {
                _viewModel.AddLogMessage($"✨ Casting skill {skillId} at target {targetId:X4}...", LogLevel.Information);
                await _characterService.SendTargetedSkillAsync(skillId, targetId);
            }
            else { _viewModel.AddLogMessage("Usage: skill <skillId> <targetId>", LogLevel.Warning); }
        }

        private async Task HandleSkillNearCommandAsync(string[] args)
        {
            if (!IsInGame) { _viewModel.AddLogMessage("Cannot cast - not in game.", LogLevel.Warning); return; }
            if (args.Length != 1 || !ushort.TryParse(args[0], out ushort skillId))
            {
                _viewModel.AddLogMessage("Usage: skillnear <skillId>", LogLevel.Warning);
                return;
            }
            var target = FindNearestNpc(3);
            if (target == null) { _viewModel.AddLogMessage("No target in range.", LogLevel.Information); return; }
            _viewModel.AddLogMessage($"✨ Casting skill {skillId} at nearest '{target.Name}' {target.Id:X4} ({target.PositionX},{target.PositionY})...", LogLevel.Information);
            await _characterService.SendTargetedSkillAsync(skillId, target.Id);
        }

        private NpcScopeObject? FindNearestNpc(double maxDistance)
        {
            return _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Select(n => new
                {
                    Obj = n,
                    Distance = Math.Sqrt(Math.Pow(n.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(n.PositionY - (int)_characterState.PositionY, 2))
                })
                .Where(x => x.Distance <= maxDistance)
                .OrderBy(x => x.Distance)
                .Select(x => x.Obj)
                .FirstOrDefault();
        }

        // Lorencia hunting monster types (0..14); town NPCs use higher type numbers.
        private static readonly HashSet<ushort> HuntableTypes = new(Enumerable.Range(0, 15).Select(i => (ushort)i));

        private NpcScopeObject? FindNearestMonster(double maxDistance)
        {
            return _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .OfType<NpcScopeObject>()
                .Where(n => HuntableTypes.Contains(n.TypeNumber))
                .Where(n => n.PositionX != 0 || n.PositionY != 0)
                .Select(n => new
                {
                    Obj = n,
                    Distance = Math.Sqrt(Math.Pow(n.PositionX - (int)_characterState.PositionX, 2) + Math.Pow(n.PositionY - (int)_characterState.PositionY, 2))
                })
                .Where(x => x.Distance <= maxDistance)
                .OrderBy(x => x.Distance)
                .Select(x => x.Obj)
                .FirstOrDefault();
        }

        private byte GetDirectionToward(byte targetX, byte targetY)
        {
            int dx = targetX - _characterState.PositionX;
            int dy = targetY - _characterState.PositionY;
            if (dx == 0 && dy == 0) return 0;
            double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
            int sector = (int)Math.Round(angle / 45.0);
            sector %= 8; if (sector < 0) sector += 8;
            return (byte)((sector + 4) % 8);
        }

        private void StartFarm()
        {
            if (_farmCts != null)
            {
                _viewModel.AddLogMessage("🌾 Farm is already running.", LogLevel.Warning);
                return;
            }

            _farmCts = new CancellationTokenSource();
            var token = _farmCts.Token;
            _ = Task.Run(async () =>
            {
                _logger.LogInformation("🌾 Farm loop started.");
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (!IsInGame)
                        {
                            await Task.Delay(1000, token);
                            continue;
                        }

                        uint hp = _characterState.CurrentHealth;
                        uint maxHp = Math.Max(1u, _characterState.MaximumHealth);
                        if (hp * 100 / maxHp < 30)
                        {
                            _logger.LogWarning("🌾 Farm paused: low HP {Hp}/{Max}.", hp, maxHp);
                            break;
                        }

                        var target = FindNearestMonster(2.0);
                        if (target != null)
                        {
                            await _characterService.SendHitRequestAsync(target.Id, 0, GetDirectionToward(target.PositionX, target.PositionY));
                        }
                        else
                        {
                            var far = FindNearestMonster(8.0);
                            if (far != null)
                            {
                                byte standardDir = GetDirectionToward(far.PositionX, far.PositionY);
                                await _characterService.SendWalkRequestAsync(_characterState.PositionX, _characterState.PositionY, new[] { TranslateDirection(standardDir) });
                            }
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "💥 Farm loop error.");
                    }

                    try { await Task.Delay(2000, token); } catch (OperationCanceledException) { break; }
                }

                _logger.LogInformation("🌾 Farm loop stopped.");
            }, token);
        }

        private void StopFarm()
        {
            if (_farmCts == null)
            {
                _viewModel.AddLogMessage("🌾 Farm is not running.", LogLevel.Information);
                return;
            }

            _farmCts.Cancel();
            _farmCts.Dispose();
            _farmCts = null;
            _logger.LogInformation("🌾 Farm stop requested.");
        }

        private byte GetDirectionToTarget(ushort targetId)
        {
            var target = _scopeManager.GetScopeItems(ScopeObjectType.Npc)
                .FirstOrDefault(o => o.Id == targetId || o.RawId == targetId);
            if (target == null) return 0;
            int dx = target.PositionX - _characterState.PositionX;
            int dy = target.PositionY - _characterState.PositionY;
            if (dx == 0 && dy == 0) return 0;
            double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI; // 0 = East, 90 = North
            int sector = (int)Math.Round(angle / 45.0);
            sector %= 8; if (sector < 0) sector += 8;
            // standard MU: 0=W, 1=SW, 2=S, 3=SE, 4=E, 5=NE, 6=N, 7=NW
            return (byte)((sector + 4) % 8);
        }

        // --- Metody pomocnicze (prywatne) ---
        public void SignalMovementHandled()
        {
            if (_isWalking)
            {
                _logger.LogDebug("🚶 Movement processed, unlocking walk command.");
                _isWalking = false;
            }
        }

        public void SignalMovementHandledIfWalking()
        {
            if (_isWalking)
            {
                _logger.LogWarning("🚶 Releasing walk lock due to error or unexpected state.");
                _isWalking = false;
            }
        }

        private async Task StartWalkSequenceAsync(byte[] path, byte? targetX = null, byte? targetY = null)
        {
            var translatedPath = path.Select(TranslateDirection).ToArray();
            if (translatedPath.Length == 0) return;
            _isWalking = true;
            _ = Task.Run(async () =>
            {
                await Task.Delay(4500);
                if (_isWalking)
                {
                    _logger.LogWarning("🚶 Walk lock watchdog released a stuck walk state.");
                    _isWalking = false;
                }
            });
            try
            {
                byte firstTranslatedStep = translatedPath[0];
                byte animationNumber = 1;
                _viewModel.AddLogMessage($"🚶 Sending walk sequence ({translatedPath.Length} steps)...", LogLevel.Debug);
                await _characterService.SendAnimationRequestAsync(firstTranslatedStep, animationNumber);
                await _characterService.SendWalkRequestAsync(_characterState.PositionX, _characterState.PositionY, translatedPath);
            }
            catch (Exception ex)
            {
                _viewModel.AddLogMessage($"Error during walk sequence: {ex.Message}", LogLevel.Error);
                _isWalking = false;
            }
        }

        private byte TranslateDirection(byte standardDirection)
        {
            if (_serverDirectionMap.TryGetValue(standardDirection, out byte serverDirection))
            {
                return serverDirection;
            }
            _logger.LogWarning("No translation found for direction {StandardDir}, using original.", standardDirection);
            return standardDirection;
        }

        private byte[] GenerateSimplePathTowards(byte startX, byte startY, byte targetX, byte targetY)
        {
            const int MaxStepsPerPacket = 15;
            var path = new List<byte>(MaxStepsPerPacket);
            int currentX = startX; int currentY = startY;

            for (int i = 0; i < MaxStepsPerPacket; i++)
            {
                int dx = targetX - currentX; int dy = targetY - currentY;
                if (dx == 0 && dy == 0) break;
                byte bestDirection = 0xFF;

                if (dx == 0) bestDirection = dy > 0 ? (byte)2 : (byte)6; // S lub N
                else if (dy == 0) bestDirection = dx > 0 ? (byte)4 : (byte)0; // E lub W
                else if (dx > 0 && dy > 0) bestDirection = 3; // SE
                else if (dx < 0 && dy > 0) bestDirection = 1; // SW
                else if (dx > 0 && dy < 0) bestDirection = 5; // NE
                else if (dx < 0 && dy < 0) bestDirection = 7; // NW

                if (bestDirection <= 7)
                {
                    path.Add(bestDirection);
                    switch (bestDirection) { case 0: currentX--; break; case 1: currentX--; currentY++; break; case 2: currentY++; break; case 3: currentX++; currentY++; break; case 4: currentX++; break; case 5: currentX++; currentY--; break; case 6: currentY--; break; case 7: currentX--; currentY--; break; }
                }
                else { _viewModel.AddLogMessage($"Pathfinding failed from ({currentX},{currentY}) to ({targetX},{targetY})", LogLevel.Warning); break; }
            }
            return path.ToArray();
        }

        private async Task AttemptPickupWithRetryAsync(ushort targetItemIdRaw)
        {
            int attempts = 0; const int maxAttempts = 3; bool pickupSuccess = false;
            DateTime startTime = DateTime.UtcNow; const int retryDelayMs = 200; const int timeoutSeconds = 5;

            while (!pickupSuccess && attempts < maxAttempts && (DateTime.UtcNow - startTime).TotalSeconds < timeoutSeconds)
            {
                PickupHandled = false; LastPickupSucceeded = false;
                await SendPickupRequestAsync(targetItemIdRaw);
                await Task.Delay(retryDelayMs);

                if (PickupHandled) { pickupSuccess = LastPickupSucceeded; break; }
                else { _viewModel.AddLogMessage($"Pickup attempt {attempts + 1}: No response yet...", LogLevel.Debug); }

                attempts++;
            }

            if (!PickupHandled) { _viewModel.AddLogMessage("Pickup attempt timed out or failed without response.", LogLevel.Warning); }
            else if (pickupSuccess) { _viewModel.AddLogMessage("✅ Pickup successful confirmed.", LogLevel.Information); }
            else { _viewModel.AddLogMessage("❌ Pickup failed or item stacked.", LogLevel.Warning); }
        }

        private async Task SendPickupRequestAsync(ushort targetItemIdRaw)
        {
            ushort itemIdMasked = (ushort)(targetItemIdRaw & 0x7FFF);
            try
            {
                if (_packetRouter.TargetVersion == TargetProtocolVersion.Version075)
                {
                    await _connectionManager.Connection.SendPickupItemRequest075Async(itemIdMasked);
                }
                else
                {
                    await _connectionManager.Connection.SendPickupItemRequestAsync(itemIdMasked);
                }
                _viewModel.AddLogMessage($"✔️ Pickup request sent for RAW ID {targetItemIdRaw:X4}.", LogLevel.Information);
            }
            catch (Exception ex)
            {
                _viewModel.AddLogMessage($"💥 Error sending pickup packet for Masked ID {itemIdMasked:X4}: {ex.Message}", LogLevel.Error);
            }
        }

        public void SetInGameStatus(bool inGame)
        {
            bool changed = _characterState.IsInGame != inGame;
            _characterState.IsInGame = inGame;

            if (changed)
            {
                if (inGame)
                {
                    _currentState = ClientConnectionState.InGame;
                    _viewModel.AddLogMessage("🟢 Character is now in-game. Enter commands in the input box.", LogLevel.Information);
                }
                else
                {
                    if (_connectionManager.IsConnected)
                    {
                        _currentState = ClientConnectionState.ConnectedToGameServer;
                        _viewModel.AddLogMessage("🚪 Character left the game world (still connected). Select a character.", LogLevel.Information);
                    }
                    else
                    {
                        _currentState = ClientConnectionState.Disconnected;
                        _viewModel.AddLogMessage("🚪 Character left the game world (disconnected).", LogLevel.Information);
                    }
                }
                _viewModel.UpdateConnectionState(_currentState);
                _viewModel.UpdateCharacterStateDisplay();
            }
        }

        private ValueTask HandlePacketAsync(ReadOnlySequence<byte> sequence)
        {
            return new ValueTask(_packetRouter.RoutePacketAsync(sequence));
        }

        private ValueTask HandleDisconnectAsync()
        {
            _currentState = ClientConnectionState.Disconnected;
            _viewModel.UpdateConnectionState(_currentState);
            _viewModel.AddLogMessage("🔌 Connection lost.", LogLevel.Warning);
            SetInGameStatus(false);
            return new ValueTask(_packetRouter.OnDisconnected());
        }

        public async ValueTask DisposeAsync()
        {
            _viewModel.AddLogMessage("🧹 Disposing client resources...", LogLevel.Information);
            _cancellationTokenSource?.Cancel();
            await _connectionManager.DisposeAsync();
            _cancellationTokenSource?.Dispose();
            _viewModel.AddLogMessage("🛑 Client stopped.", LogLevel.Information);
            GC.SuppressFinalize(this);
        }

        internal void UpdateConsoleTitle()
        {
            return;
        }

        /// <summary>
        /// Watches /tmp/mucc_cmd for command lines and executes them.
        /// This allows deterministic, script-driven control without GUI interaction.
        /// </summary>
        private void StartFileCommandWatcher()
        {
            const string commandFilePath = "/tmp/mucc_cmd";
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        if (File.Exists(commandFilePath))
                        {
                            string content = (await File.ReadAllTextAsync(commandFilePath)).Trim();
                            try { File.Delete(commandFilePath); } catch { }
                            foreach (var rawLine in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                            {
                                string line = rawLine.Trim();
                                if (line.Length == 0) continue;
                                _logger.LogInformation("📥 File command: {Command}", line);
                                _ = Task.Run(() => ProcessCommandAsync(line));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "💥 File command watcher error.");
                    }

                    await Task.Delay(200);
                }
            });
        }
    }
}