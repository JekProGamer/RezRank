using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RezZeuse;

public sealed class RezZeusePlugin : BasePlugin
{
    public override string ModuleName => "RezZeuse";
    public override string ModuleVersion => "1.0.0";
    public override string ModuleAuthor => "JekProGamer";
    public override string ModuleDescription => "Rank reward: reusable Zeus with configurable recharge.";

    private PluginConfig _config = new();
    private string _connectionString = string.Empty;
    private CancellationTokenSource? _shutdown;
    private readonly Dictionary<string, int> _cooldownGeneration = new(StringComparer.Ordinal);
    private readonly HashSet<string> _eligiblePlayers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _cooldownEndsUtc = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _previousAttackState = new(StringComparer.Ordinal);

    public override void Load(bool hotReload)
    {
        try
        {
            _shutdown = new CancellationTokenSource();
            var configPath = Path.Combine(ModuleDirectory, "config.json");

            if (!File.Exists(configPath))
            {
                File.WriteAllText(configPath, JsonConvert.SerializeObject(new PluginConfig(), Formatting.Indented));
                Logger.LogWarning("RezZeuse: default config created at {ConfigPath}. Set MySQL credentials before enabling the module.", configPath);
            }

            _config = JsonConvert.DeserializeObject<PluginConfig>(File.ReadAllText(configPath)) ?? new PluginConfig();
            if (!_config.Enabled)
            {
                Logger.LogInformation("RezZeuse: module is disabled in config.");
                return;
            }

            if (_config.RechargeSeconds < 1)
                throw new InvalidOperationException("RechargeSeconds must be at least 1.");

            _connectionString = BuildConnectionString(_config.Database);

            RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
            RegisterEventHandler<EventWeaponFire>(OnWeaponFire);
            RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
            RegisterEventHandler<EventPlayerDisconnect>(OnPlayerDisconnect);
            RegisterListener<Listeners.OnTick>(OnTick);

            Logger.LogInformation(
                "RezZeuse loaded. Required rank: {Rank} ({MinXp} XP), recharge: {Recharge}s.",
                _config.RequiredRank, _config.RequiredMinXp, _config.RechargeSeconds);
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "RezZeuse failed to load.");
        }
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn gameEvent, GameEventInfo info)
    {
        var player = gameEvent.Userid;
        if (player == null || !player.IsValid || player.IsBot || player.IsHLTV)
            return HookResult.Continue;

        if (!_config.GiveOnSpawn)
            return HookResult.Continue;

        var steamId = player.SteamID.ToString();
        AddTimer(0.35f, () => _ = CheckRankAndGiveZeusAsync(player, steamId));
        return HookResult.Continue;
    }

    private async Task CheckRankAndGiveZeusAsync(CCSPlayerController player, string steamId)
    {
        try
        {
            var xp = await GetPlayerXpAsync(steamId, _shutdown?.Token ?? CancellationToken.None);
            Server.NextFrame(() =>
            {
                if (!IsSamePlayer(player, steamId))
                    return;

                if (xp < _config.RequiredMinXp)
                {
                    _eligiblePlayers.Remove(steamId);
                    return;
                }

                _eligiblePlayers.Add(steamId);
                if (player.PlayerPawn.Value == null)
                    return;

                var zeus = FindWeapon(player, "weapon_taser");
                if (zeus == null)
                    zeus = player.GiveNamedItem<CBasePlayerWeapon>("weapon_taser");

                if (zeus != null && zeus.IsValid)
                {
                    zeus.Clip1 = 1;
                    Logger.LogDebug("RezZeuse: gave/refilled Zeus for {SteamId}.", steamId);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Module is unloading.
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "RezZeuse: failed to check rank for {SteamId}.", steamId);
        }
    }

    private HookResult OnWeaponFire(EventWeaponFire gameEvent, GameEventInfo info)
    {
        var player = gameEvent.Userid;
        if (player == null || !player.IsValid || player.IsBot || player.IsHLTV)
            return HookResult.Continue;

        if (!string.Equals(gameEvent.Weapon, "taser", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(gameEvent.Weapon, "weapon_taser", StringComparison.OrdinalIgnoreCase))
            return HookResult.Continue;

        var steamId = player.SteamID.ToString();
        if (!_eligiblePlayers.Contains(steamId))
            return HookResult.Continue;

        var generation = _cooldownGeneration.TryGetValue(steamId, out var current) ? current + 1 : 1;
        _cooldownGeneration[steamId] = generation;
        _cooldownEndsUtc[steamId] = DateTime.UtcNow.AddSeconds(_config.RechargeSeconds);

        if (_config.SwitchToSlot1AfterShot)
        {
            Server.NextFrame(() =>
            {
                if (!IsSamePlayer(player, steamId) || player.PlayerPawn.Value == null)
                    return;

                if (FindWeapon(player, _config.Slot1RequiredWeapon) != null)
                    player.ExecuteClientCommand("slot1");
            });
        }

        player.PrintToChat(FormatMessage(_config.Messages.RechargeStarted,
            ("%SECONDS%", _config.RechargeSeconds.ToString())));

        AddTimer(_config.RechargeSeconds, () =>
        {
            if (!IsSamePlayer(player, steamId))
                return;

            if (!_cooldownGeneration.TryGetValue(steamId, out var latest) || latest != generation)
                return;

            _cooldownEndsUtc.Remove(steamId);
            var zeus = FindWeapon(player, "weapon_taser");
            if (zeus == null || !zeus.IsValid)
            {
                // The player may have changed life or the weapon entity may have been recreated.
                zeus = player.GiveNamedItem<CBasePlayerWeapon>("weapon_taser");
            }

            if (zeus != null && zeus.IsValid)
            {
                zeus.Clip1 = 1;
                player.PrintToChat(FormatMessage(_config.Messages.RechargeReady));
            }
        });

        return HookResult.Continue;
    }

    private HookResult OnPlayerDisconnect(EventPlayerDisconnect gameEvent, GameEventInfo info)
    {
        if (gameEvent.Xuid != 0)
        {
            var steamId = gameEvent.Xuid.ToString();
            _cooldownGeneration.Remove(steamId);
            _cooldownEndsUtc.Remove(steamId);
            _previousAttackState.Remove(steamId);
            _eligiblePlayers.Remove(steamId);
        }

        return HookResult.Continue;
    }

    private void OnTick()
    {
        foreach (var player in Utilities.GetPlayers())
        {
            if (!player.IsValid || player.IsBot || player.IsHLTV) continue;
            var steamId = player.SteamID.ToString();
            var attackPressed = (player.Buttons & PlayerButtons.Attack) != 0;
            var wasAttackPressed = _previousAttackState.GetValueOrDefault(steamId);
            _previousAttackState[steamId] = attackPressed;
            if (!attackPressed || wasAttackPressed || !_eligiblePlayers.Contains(steamId) ||
                !_cooldownEndsUtc.TryGetValue(steamId, out var cooldownEnd)) continue;
            var remaining = (int)Math.Ceiling((cooldownEnd - DateTime.UtcNow).TotalSeconds);
            if (remaining > 0) player.PrintToChat(FormatMessage(_config.Messages.WaitRemaining,
                ("%SECONDS%", remaining.ToString())));
        }
    }

    private HookResult OnPlayerDeath(EventPlayerDeath gameEvent, GameEventInfo info)
    {
        var attacker = gameEvent.Attacker;
        var victim = gameEvent.Userid;
        if (attacker == null || victim == null || !attacker.IsValid || !victim.IsValid ||
            attacker.IsBot || attacker.IsHLTV || attacker.SteamID == victim.SteamID) return HookResult.Continue;
        if (!string.Equals(gameEvent.Weapon, "taser", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(gameEvent.Weapon, "weapon_taser", StringComparison.OrdinalIgnoreCase)) return HookResult.Continue;
        var steamId = attacker.SteamID.ToString();
        _ = AwardZeusKillXpAsync(attacker, steamId, attacker.PlayerName);
        return HookResult.Continue;
    }

    private async Task AwardZeusKillXpAsync(CCSPlayerController player, string steamId, string playerName)
    {
        try
        {
            const string sql = "INSERT INTO rezrank_players (steam_id, last_known_name, xp, last_activity) VALUES (@steamId, @playerName, @xp, UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE xp = xp + @xp, last_known_name = @playerName, last_activity = UTC_TIMESTAMP(6);";
            var cancellationToken = _shutdown?.Token ?? CancellationToken.None;
            await using var connection = new MySqlConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@steamId", steamId);
            command.Parameters.AddWithValue("@playerName", playerName);
            command.Parameters.AddWithValue("@xp", _config.KillXpReward);
            await command.ExecuteNonQueryAsync(cancellationToken);
            Server.NextFrame(() => {
                if (IsSamePlayer(player, steamId)) player.PrintToChat(FormatMessage(_config.Messages.KillXpAwarded,
                    ("%XP%", _config.KillXpReward.ToString())));
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Logger.LogError(exception, "RezZeuse: failed to award Zeus kill XP to {SteamId}.", steamId); }
    }
    private async Task<long> GetPlayerXpAsync(string steamId, CancellationToken cancellationToken)
    {
        const string sql = "SELECT xp FROM rezrank_players WHERE steam_id = @steamId LIMIT 1;";

        await using var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@steamId", steamId);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result == null || result == DBNull.Value ? 0L : Convert.ToInt64(result);
    }

    private static CBasePlayerWeapon? FindWeapon(CCSPlayerController player, string designerName)
    {
        return player.PlayerPawn.Value?.WeaponServices?.MyWeapons
            .Select(handle => handle.Value)
            .FirstOrDefault(weapon =>
                weapon != null &&
                weapon.IsValid &&
                string.Equals(weapon.DesignerName, designerName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSamePlayer(CCSPlayerController player, string steamId)
    {
        return player.IsValid &&
               player.Connected == PlayerConnectedState.Connected &&
               player.SteamID.ToString() == steamId;
    }

    private static string FormatMessage(string template, params (string Key, string Value)[] replacements)
    {
        var result = template;
        foreach (var (key, value) in replacements)
            result = result.Replace(key, value, StringComparison.OrdinalIgnoreCase);

        // PrintToChat does not parse textual tags. Convert {WHITE}, {GREEN},
        // {ORANGE}, and every other ChatColors tag to its actual control character.
        foreach (var field in typeof(CounterStrikeSharp.API.Modules.Utils.ChatColors)
                     .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            if (field.FieldType != typeof(char))
                continue;

            var tag = $"{{{field.Name}}}";
            var colorCode = field.GetValue(null)?.ToString();
            if (!string.IsNullOrEmpty(colorCode))
                result = result.Replace(tag, colorCode, StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }
    private static string BuildConnectionString(DatabaseConfig config)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = config.Host,
            Port = config.Port,
            Database = config.Name,
            UserID = config.Username,
            Password = config.Password,
            SslMode = Enum.TryParse<MySqlSslMode>(config.SslMode, true, out var mode)
                ? mode
                : MySqlSslMode.Preferred,
            Pooling = true,
            ConnectionTimeout = 10
        };

        return builder.ConnectionString;
    }

    public override void Unload(bool hotReload)
    {
        _shutdown?.Cancel();
        _shutdown?.Dispose();
        _cooldownGeneration.Clear();
        _cooldownEndsUtc.Clear();
        _previousAttackState.Clear();
        _eligiblePlayers.Clear();
    }

    private sealed class PluginConfig
    {
        public bool Enabled { get; set; } = true;
        public DatabaseConfig Database { get; set; } = new();
        public string RequiredRank { get; set; } = "Gold Nova I";
        public long RequiredMinXp { get; set; } = 1400;
        public int RechargeSeconds { get; set; } = 10;
        public int KillXpReward { get; set; } = 30;
        public bool GiveOnSpawn { get; set; } = true;
        public bool SwitchToSlot1AfterShot { get; set; } = true;
        public string Slot1RequiredWeapon { get; set; } = "weapon_ssg08";
        public MessageConfig Messages { get; set; } = new();
    }

    private sealed class DatabaseConfig
    {
        public string Host { get; set; } = "127.0.0.1";
        public uint Port { get; set; } = 3306;
        public string Name { get; set; } = "rezrank";
        public string Username { get; set; } = "root";
        public string Password { get; set; } = "CHANGE_ME";
        public string SslMode { get; set; } = "Preferred";
    }

    private sealed class MessageConfig
    {
        public string RechargeStarted { get; set; } =
            "{WHITE}[{RED}RezZeuse{WHITE}] {SILVER}Ты использовал Zeus. Перезарядка: %SECONDS% сек.";
        public string WaitRemaining { get; set; } =
            "{WHITE}[{RED}RezZeuse{WHITE}] {SILVER}Zeus ещё перезаряжается. Осталось: %SECONDS% сек.";
        public string RechargeReady { get; set; } =
            "{WHITE}[{RED}RezZeuse{WHITE}] {SILVER}Zeus снова готов к выстрелу!";
        public string KillXpAwarded { get; set; } =
            "{WHITE}[{RED}RezZeuse{WHITE}] {SILVER}За убийство с Zeus начислено +%XP% XP.";
    }
}
