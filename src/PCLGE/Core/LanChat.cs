using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Pclge.Core;

/// <summary>
///     房间制局域网联机：邀请码 6 位数字，协议 [PING]邀请码||昵称 / [CHAT]邀请码||昵称||消息 / [BYE]邀请码||昵称，
///     UDP 广播端口 25567。只有邀请码一致的两端才会互相发现、收发消息。
/// </summary>
public sealed class LanChat : IDisposable
{
    public const int DefaultPort = 25567;

    private UdpClient _client;
    private string _nick = "玩家";
    private string _code = "";
    private volatile bool _running;
    private readonly HashSet<string> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private int _port = DefaultPort;

    public event Action<string, string, bool> OnChat;   // 昵称, 消息, 是否本人
    public event Action OnPeersChanged;
    public event Action<string> OnSystem;

    public bool Running => _running;
    public bool IsHost { get; private set; }
    public string RoomCode => _code;
    public int Port => _port;

    public IReadOnlyCollection<string> Peers
    {
        get { lock (_lock) return _peers.ToList(); }
    }

    /// <summary>创建房间：生成邀请码并开始广播，返回邀请码。</summary>
    public string Host(string nick, int port = DefaultPort)
    {
        _code = NewCode();
        IsHost = true;
        StartCore(nick, port);
        OnSystem?.Invoke("房间已创建，邀请码 " + _code);
        return _code;
    }

    /// <summary>加入房间：用好友给的邀请码。</summary>
    public void Join(string nick, string code, int port = DefaultPort)
    {
        var trimmed = (code ?? "").Trim();
        if (!IsValidCode(trimmed)) throw new Exception("邀请码是 6 位数字");
        _code = trimmed;
        IsHost = false;
        StartCore(nick, port);
        OnSystem?.Invoke("正在加入房间 " + _code);
    }

    /// <summary>兼容旧调用：不带邀请码的裸局域网模式。</summary>
    public void Start(string nick, int port = DefaultPort)
    {
        _code = "";
        IsHost = true;
        StartCore(nick, port);
    }

    private void StartCore(string nick, int port)
    {
        if (_running) Stop();
        _nick = string.IsNullOrWhiteSpace(nick) ? "玩家" : nick.Trim();
        _port = port;
        lock (_lock) _peers.Clear();
        _client = new UdpClient();
        _client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _client.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
        _client.EnableBroadcast = true;
        _running = true;
        new Thread(Loop) { IsBackground = true, Name = "pclge-lan-chat" }.Start();
        Broadcast(PingPacket());
        OnSystem?.Invoke("联机已启动，昵称 " + _nick + "，端口 " + _port);
    }

    public static string NewCode() => Random.Shared.Next(0, 1000000).ToString("D6");

    public static bool IsValidCode(string code) =>
        code is { Length: 6 } && code.All(char.IsDigit);

    private string PingPacket() => "[PING]" + _code + "||" + _nick;

    private void Loop()
    {
        while (_running)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var data = _client.Receive(ref remote);
                var text = Encoding.UTF8.GetString(data);
                if (!TrySplit(text, out var code, out var kind, out var payload)) continue;
                if (!string.Equals(code, _code, StringComparison.Ordinal)) continue;

                switch (kind)
                {
                    case "CHAT":
                    {
                        var i = payload.IndexOf("||", StringComparison.Ordinal);
                        if (i <= 0) break;
                        var nick = payload[..i];
                        var message = payload[(i + 2)..];
                        var self = string.Equals(nick, _nick, StringComparison.OrdinalIgnoreCase);
                        var added = AddPeer(nick);
                        OnChat?.Invoke(nick, message, self);
                        if (added) OnPeersChanged?.Invoke();
                        break;
                    }
                    case "PING":
                    {
                        if (string.Equals(payload, _nick, StringComparison.OrdinalIgnoreCase)) break;
                        if (AddPeer(payload))
                        {
                            OnPeersChanged?.Invoke();
                            Broadcast(PingPacket());
                        }
                        break;
                    }
                    case "BYE":
                        lock (_lock) _peers.Remove(payload);
                        OnPeersChanged?.Invoke();
                        break;
                }
            }
            catch (SocketException)
            {
                if (!_running) return;
                Thread.Sleep(200);
            }
            catch
            {
                Thread.Sleep(200);
            }
        }
    }

    /// <summary>把 [PING]邀请码||内容 拆成 邀请码 / 类型 / 内容。</summary>
    private static bool TrySplit(string text, out string code, out string kind, out string payload)
    {
        code = "";
        kind = "";
        payload = "";
        string tag;
        if (text.StartsWith("[CHAT]")) tag = "[CHAT]";
        else if (text.StartsWith("[PING]")) tag = "[PING]";
        else if (text.StartsWith("[BYE]")) tag = "[BYE]";
        else return false;
        kind = tag[1..^1];
        var rest = text[tag.Length..];
        var sep = rest.IndexOf("||", StringComparison.Ordinal);
        if (sep < 0) return false;
        code = rest[..sep];                    // 空字符串 = 裸局域网模式
        payload = rest[(sep + 2)..];
        return true;
    }

    private bool AddPeer(string nick)
    {
        if (string.IsNullOrWhiteSpace(nick)) return false;
        lock (_lock) return _peers.Add(nick);
    }

    public void Send(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Broadcast("[CHAT]" + _code + "||" + _nick + "||" + message);
        OnChat?.Invoke(_nick, message, true);
    }

    public void Heartbeat() => Broadcast(PingPacket());

    private void Broadcast(string text)
    {
        var client = _client;
        if (client == null) return;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            client.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, _port));
            // 同时向回环发送，方便同一台电脑多开测试
            client.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, _port));
        }
        catch
        {
            // 广播失败不影响本地聊天
        }
    }

    public void Stop()
    {
        if (!_running) return;
        Broadcast("[BYE]" + _code + "||" + _nick);
        _running = false;
        try { _client?.Close(); } catch { }
        _client = null;
        lock (_lock) _peers.Clear();
        IsHost = false;
        OnPeersChanged?.Invoke();
    }

    public void Dispose() => Stop();
}
