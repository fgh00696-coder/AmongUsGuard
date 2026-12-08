using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Impostor.Api.Events;
using Impostor.Api.Events.Client;
using Impostor.Api.Events.Player;
using Impostor.Api.Innersloth;
using Impostor.Api.Net;
using Impostor.Api.Plugins;
using Microsoft.Extensions.Logging;

namespace AntiCheat;

[ImpostorPlugin("com.example.anticheat", "AntiCheat", "you", "1.0.0")]
public class AntiCheatPlugin : PluginBase
{
    private readonly ILogger<AntiCheatPlugin> _logger;
    private readonly IEventManager _eventManager;
    private IDisposable? _unregister;

    public AntiCheatPlugin(ILogger<AntiCheatPlugin> logger, IEventManager eventManager)
    {
        _logger = logger;
        _eventManager = eventManager;
    }

    public override ValueTask EnableAsync()
    {
        var blacklist = new Blacklist("blacklist.json", _logger);
        _unregister = _eventManager.RegisterListener(new AntiCheatListener(_logger, blacklist));
        _logger.LogInformation("AntiCheat enabled");
        return default;
    }

    public override ValueTask DisableAsync()
    {
        _unregister?.Dispose();
        return default;
    }
}

public class Blacklist
{
    private readonly string _path;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private HashSet<string> _ips = new();
    private readonly FileSystemWatcher? _watcher;

    public Blacklist(string path, ILogger logger)
    {
        _path = Path.GetFullPath(path);
        _logger = logger;
        Load();

        var dir = Path.GetDirectoryName(_path)!;
        _watcher = new FileSystemWatcher(dir, Path.GetFileName(_path));
        _watcher.Changed += (_, _) => Load();
        _watcher.EnableRaisingEvents = true;
    }

    public bool Contains(string ip)
    {
        lock (_lock) return _ips.Contains(ip);
    }

    public void Add(string ip)
    {
        lock (_lock)
        {
            if (!_ips.Add(ip)) return;
            Save();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                lock (_lock) { _ips = new(); Save(); }
                return;
            }

            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_path)) ?? new();
            lock (_lock) _ips = new HashSet<string>(list);
            _logger.LogInformation("Blacklist loaded: {Count} entries", list.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load blacklist");
        }
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(_path,
                JsonSerializer.Serialize(_ips.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save blacklist");
        }
    }
}

public class AntiCheatListener : IEventListener
{
    private const int MaxViolations = 3;
    private const double MinKillCooldown = 10;
    private const double MaxKillDistance = 6.0;
    private const int ChatLimit = 5;
    private const double ChatWindowSec = 3;

    private readonly ILogger _logger;
    private readonly Blacklist _blacklist;
    private readonly ConcurrentDictionary<string, int> _violations = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastKill = new();
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _chat = new();

    public AntiCheatListener(ILogger logger, Blacklist blacklist)
    {
        _logger = logger;
        _blacklist = blacklist;
    }

    private static string IpOf(IClient client) => client.Connection.EndPoint.Address.ToString();

    [EventListener]
    public async ValueTask OnConnected(IClientConnectedEvent e)
    {
        var ip = IpOf(e.Client);
        if (_blacklist.Contains(ip))
        {
            _logger.LogInformation("Blocked banned IP {Ip}", ip);
            await e.Client.DisconnectAsync(DisconnectReason.Custom, "You are banned");
        }
    }

    [EventListener]
    public async ValueTask OnMurder(IPlayerMurderEvent e)
    {
        var client = e.ClientPlayer.Client;
        var ip = IpOf(client);

        if (!e.PlayerControl.PlayerInfo.IsImpostor)
        {
            await Violation(client, ip, "kill by non-impostor");
            return;
        }

        var now = DateTime.UtcNow;
        if (_lastKill.TryGetValue(ip, out var last) && (now - last).TotalSeconds < MinKillCooldown)
        {
            await Violation(client, ip, "kill cooldown");
        }
        _lastKill[ip] = now;

        var a = e.PlayerControl.NetworkTransform.Position;
        var b = e.Victim.NetworkTransform.Position;
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        if (Math.Sqrt(dx * dx + dy * dy) > MaxKillDistance)
        {
            await Violation(client, ip, "kill distance");
        }
    }

    [EventListener]
    public async ValueTask OnChat(IPlayerChatEvent e)
    {
        var client = e.ClientPlayer.Client;
        var ip = IpOf(client);
        var q = _chat.GetOrAdd(ip, _ => new Queue<DateTime>());
        var now = DateTime.UtcNow;

        bool spam;
        lock (q)
        {
            q.Enqueue(now);
            while (q.Count > 0 && (now - q.Peek()).TotalSeconds > ChatWindowSec) q.Dequeue();
            spam = q.Count > ChatLimit;
        }

        if (spam) await Violation(client, ip, "chat spam");
    }

    private async ValueTask Violation(IClient client, string ip, string reason)
    {
        var count = _violations.AddOrUpdate(ip, 1, (_, v) => v + 1);
        _logger.LogWarning("Violation {Count}/{Max} from {Ip}: {Reason}", count, MaxViolations, ip, reason);

        if (count >= MaxViolations)
        {
            _blacklist.Add(ip);
            _logger.LogWarning("AUTOBAN {Ip} ({Reason})", ip, reason);
            await client.DisconnectAsync(DisconnectReason.Custom, "Banned for cheating");
        }
    }
}
