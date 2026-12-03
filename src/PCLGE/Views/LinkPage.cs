using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Pclge.Core;
using Pclge.Ui;

namespace Pclge.Views;

/// <summary>联机页：房间制（创建房间 / 邀请码加入 / 退出联机）+ 房间成员与消息。</summary>
public sealed class LinkPage : IPage
{
    private readonly MainWindow _shell;
    private readonly LanChat _chat = new();

    private readonly TextBlock _stateText = new()
    {
        FontSize = 15,
        FontWeight = FontWeights.SemiBold,
        Foreground = UiKit.Muted,
        Margin = new Thickness(0, 0, 0, 8)
    };
    private readonly TextBox _codeBox = new()
    {
        IsReadOnly = true,
        FontFamily = UiKit.Mono,
        FontSize = 15,
        Width = 200,
        Height = 30,
        Background = Brushes.White,
        BorderBrush = UiKit.Line,
        BorderThickness = new Thickness(1),
        Padding = new Thickness(6, 2, 6, 2),
        VerticalContentAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 3, 8, 3)
    };
    private readonly TextBox _joinCode = new() { Width = 300, Height = 30, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(6, 2, 6, 2) };
    private readonly TextBox _nick = new() { Width = 140, Height = 30, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(6, 2, 6, 2) };
    private readonly ListBox _peers = UiKit.List(160);
    private readonly TextBox _history = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        Height = 200,
        FontFamily = UiKit.Mono,
        FontSize = 12,
        Background = Brushes.White,
        Foreground = UiKit.TextDark,
        BorderBrush = UiKit.Line,
        BorderThickness = new Thickness(1),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Padding = new Thickness(8),
        Margin = new Thickness(0, 4, 0, 6)
    };
    private readonly TextBox _input = new() { Height = 30, Margin = new Thickness(0, 6, 8, 0), Padding = new Thickness(6, 2, 6, 2) };

    private readonly Button _joinButton = UiKit.PrimaryButton("加入房间", (_, _) => { });
    private readonly Button _exitButton;
    private System.Threading.Timer _timer;

    public LinkPage(MainWindow shell)
    {
        _shell = shell;
        _shell.LanChatInstance = _chat;

        _exitButton = DangerButton("退出联机", (_, _) => Exit());
        _joinButton.Click += (_, _) => Join();
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                Send();
                e.Handled = true;
            }
        };
        _chat.OnChat += (nick, message, self) =>
        {
            _shell.Dispatcher.BeginInvoke(new Action(() =>
            {
                var time = DateTime.Now.ToString("HH:mm:ss");
                _history.AppendText("[" + time + "] " + (self ? "我" : nick) + "：" + message + Environment.NewLine);
                _history.ScrollToEnd();
            }));
        };
        _chat.OnPeersChanged += () => _shell.Dispatcher.BeginInvoke(new Action(() =>
            _peers.ItemsSource = new ObservableCollection<string>(_chat.Peers)));
        _chat.OnSystem += message => _shell.Dispatcher.BeginInvoke(new Action(() => _shell.Status(message)));
    }

    public string Title => "联机";

    public Grid Build()
    {
        var panel = new StackPanel();

        // ---- 联机状态 ----
        _stateText.Text = "未连接";
        panel.Children.Add(UiKit.Card(
            UiKit.SectionTitle("联机状态"),
            _stateText,
            UiKit.Row(UiKit.Label("邀请码"), _codeBox),
            UiKit.Row(_exitButton)));

        // ---- 创建 / 加入房间 ----
        var createButton = UiKit.PrimaryButton("创建房间", (_, _) => Create());
        createButton.MinWidth = 110;
        _joinButton.MinWidth = 110;
        _joinCode.HorizontalContentAlignment = HorizontalAlignment.Left;
        panel.Children.Add(UiKit.Card(
            UiKit.SectionTitle("创建 / 加入房间"),
            UiKit.Row(
                createButton,
                new TextBlock
                {
                    Text = "或",
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 8, 0),
                    Foreground = UiKit.Muted
                },
                _joinCode,
                _joinButton),
            UiKit.Row(UiKit.Label("昵称"), _nick, UiKit.Note("邀请码由创建房间的一方生成，6 位数字；同一局域网（或同一个虚拟局域网）内即可加入。"))));

        // ---- 房间成员 ----
        panel.Children.Add(UiKit.Card(
            UiKit.SectionTitle("房间成员"),
            _peers,
            _history,
            UiKit.Row(UiKit.Button("发送（回车）", (_, _) => Send()),
                UiKit.Button("清空记录", (_, _) => _history.Clear()),
                UiKit.Note("异地联机可以用 EasyTier / ZeroTier 组虚拟局域网，再用邀请码加入房间。")),
            _input));

        var grid = new Grid();
        grid.Children.Add(UiKit.Scroll(panel));
        return grid;
    }

    public void Refresh()
    {
        if (_nick.Text.Length == 0) _nick.Text = AccountService.CurrentName;
        if (_chat.Running)
        {
            _stateText.Text = (_chat.IsHost ? "已连接 · 你是房主" : "已连接 · 已加入房间") + " · 端口 " + _chat.Port;
            _stateText.Foreground = UiKit.Ok;
            _codeBox.Text = _chat.RoomCode;
        }
        else
        {
            _stateText.Text = "未连接";
            _stateText.Foreground = UiKit.Muted;
            _codeBox.Text = "";
        }
        _joinButton.IsEnabled = !_chat.Running;
        _peers.ItemsSource = new ObservableCollection<string>(_chat.Peers);
    }

    private void Create()
    {
        if (_chat.Running)
        {
            _shell.Status("已经在一个房间里，先退出");
            return;
        }
        try
        {
            _chat.Host(Nick());
            StartHeartbeat();
            Refresh();
            _shell.Status("房间已创建，邀请码 " + _chat.RoomCode);
        }
        catch (Exception ex)
        {
            _shell.Status("创建房间失败：" + ex.Message + "（端口可能被占用）");
        }
    }

    private void Join()
    {
        if (_chat.Running)
        {
            _shell.Status("已经在一个房间里，先退出");
            return;
        }
        var code = _joinCode.Text.Trim();
        if (!LanChat.IsValidCode(code))
        {
            _shell.Status("邀请码是 6 位数字");
            return;
        }
        try
        {
            _chat.Join(Nick(), code);
            StartHeartbeat();
            Refresh();
            _shell.Status("正在加入房间 " + code);
        }
        catch (Exception ex)
        {
            _shell.Status("加入失败：" + ex.Message);
        }
    }

    private void Exit()
    {
        if (!_chat.Running)
        {
            _shell.Status("当前没有联机");
            return;
        }
        _timer?.Dispose();
        _timer = null;
        _chat.Stop();
        Refresh();
        _shell.Status("已退出联机");
    }

    private string Nick() => string.IsNullOrWhiteSpace(_nick.Text) ? AccountService.CurrentName : _nick.Text.Trim();

    private void StartHeartbeat()
    {
        _timer?.Dispose();
        _timer = new System.Threading.Timer(_ => { if (_chat.Running) _chat.Heartbeat(); }, null, 15000, 15000);
    }

    private void Send()
    {
        var message = _input.Text.Trim();
        if (message.Length == 0) return;
        if (!_chat.Running)
        {
            _shell.Status("先创建或加入一个房间");
            return;
        }
        _chat.Send(message);
        _input.Clear();
    }

    /// <summary>退出联机用的红字描边按钮（PCL 的「危险操作」样式）。</summary>
    private static Button DangerButton(string text, RoutedEventHandler click)
    {
        var button = UiKit.Button(text, click);
        button.Foreground = UiKit.Danger;
        return button;
    }
}
