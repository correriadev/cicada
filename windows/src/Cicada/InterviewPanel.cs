using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static Cicada.Strings;

namespace Cicada.App;

sealed class InterviewPanel : Window
{
    public const string Shortcut = "Ctrl+Alt+J";

    readonly Controller app;
    readonly InterviewAudio audio;
    readonly TextBox problem;
    readonly TextBlock status, result, capture, phoneStatus;
    readonly CheckBox useAudio, phoneOnly;
    readonly Button hint, phoneButton;
    readonly ScrollViewer panelScroll;
    CancellationTokenSource? pending;
    InterviewViewer? phone;
    bool closed;
    string answerText = "";

    public InterviewPanel(Controller app, InterviewAudio audio)
    {
        this.app = app;
        this.audio = audio;
        Title = L("面试助手");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - Width - 24);
        Top = area.Top + 36;
        MaxHeight = Math.Max(1, area.Bottom - Top - 16);
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = Palette.Font;
        Background = Palette.Surface;

        useAudio = new CheckBox { Content = L("使用当前通话"), Padding = new Thickness(4, 0, 0, 0) };
        useAudio.Checked += (_, _) => audio.SetEnabled(true);
        useAudio.Unchecked += (_, _) => audio.SetEnabled(false);

        problem = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = 6000,
            Height = 92,
            Padding = new Thickness(8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        System.Windows.Automation.AutomationProperties.SetName(problem, L("题目或代码（可选）"));
        hint = Ui.Button(L("获取提示"), () => _ = RequestHint(), Ui.Kind.Primary);
        phoneButton = Ui.Button(L("连接手机"), () => _ = TogglePhone());
        phoneOnly = new CheckBox
        {
            Content = L("仅在手机上显示回答"),
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(4, 0, 0, 0),
        };
        phoneOnly.Checked += (_, _) => RenderAnswer();
        phoneOnly.Unchecked += (_, _) => RenderAnswer();
        phoneStatus = Ui.Helper("");
        status = Ui.Helper("");
        result = Ui.Text("");
        capture = Ui.Helper("");
        capture.Visibility = Visibility.Collapsed;
        var body = Ui.Stack(10, capture, useAudio,
            Ui.Helper(L("请求提示时，所选内容将发送给 OpenAI。")),
            Ui.Helper(L("题目或代码（可选）")), problem, Ui.Spread(hint, Ui.Helper(Shortcut)),
            phoneButton, phoneStatus, phoneOnly, status, result);
        body.Margin = new Thickness(16);
        panelScroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Content = panelScroll;

        SourceInitialized += (_, _) =>
        {
            if (Native.SetCaptureVisible(this, visible: false)) return;
            capture.Text = L("Windows 没能把这个窗口从屏幕共享里藏起来，对方可能看得到。");
            capture.Visibility = Visibility.Visible;
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) =>
        {
            closed = true;
            EndSession();
            _ = StopPhone();
        };
    }

    async Task TogglePhone()
    {
        phoneButton.IsEnabled = false;
        try
        {
            if (phone is not null)
            {
                if (phoneOnly.IsChecked == true) SetAnswer("");
                phoneOnly.IsChecked = false;
                phoneOnly.Visibility = Visibility.Collapsed;
                phoneStatus.Text = "";
                phoneButton.Content = L("连接手机");
                await StopPhone();
                return;
            }
            if (InterviewViewer.LocalAddress() is not { } address)
            {
                phoneStatus.Text = L("当前网络没有可用的局域网地址。");
                return;
            }
            var started = await InterviewViewer.Start(address);
            if (closed)
            {
                await started.DisposeAsync();
                return;
            }
            phone = started;
            phone.Update(status.Text, answerText);
            phoneStatus.Text = LF("在手机浏览器打开 %@，输入配对码 %@。", started.Address, started.Pin);
            phoneButton.Content = L("停止手机屏幕");
            phoneOnly.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException or System.Net.NetworkInformation.NetworkInformationException)
        {
            phoneStatus.Text = L("无法启动手机屏幕。");
        }
        finally { phoneButton.IsEnabled = true; }
    }

    async Task StopPhone()
    {
        var current = phone;
        phone = null;
        if (current is null) return;
        try { await current.DisposeAsync(); }
        catch (OperationCanceledException) { }
    }

    void SetAnswer(string message, string answer = "")
    {
        status.Text = message;
        answerText = answer;
        RenderAnswer();
        phone?.Update(message, answer);
    }

    void RenderAnswer() => result.Text = phoneOnly.IsChecked == true ? "" : answerText;

    public async Task RequestHint()
    {
        if (pending is not null) return;
        if (app.Ling.FirstPartyOpenAIKey() is null)
        {
            SetAnswer(L("请在 AI 服务设置中保存 OpenAI key。"));
            return;
        }

        var sessionId = useAudio.IsChecked == true && app.Listen.Listening ? app.Listen.SessionId : null;
        short[] pcm = sessionId is null ? [] : audio.Snapshot();
        var transcript = app.Store.RecentOriginals(sessionId);
        var question = problem.Text.Trim();
        if (pcm.Length == 0 && transcript.Length == 0 && question.Length == 0)
        {
            SetAnswer(L("粘贴题目，或开启通话并等待对方说话。"));
            return;
        }

        using var request = new CancellationTokenSource();
        pending = request;
        SetAnswer(L("正在获取提示…"));
        panelScroll.ScrollToTop();
        hint.IsEnabled = false;
        try
        {
            var text = await app.Ling.InterviewHint(pcm, transcript, question, request.Token);
            if (!request.IsCancellationRequested) SetAnswer("", text);
        }
        catch (OperationCanceledException)
        {
            if (!request.IsCancellationRequested) SetAnswer(L("OpenAI 响应超时，请重试。"));
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or InvalidDataException or JsonException or LingException or KeyNotFoundException or InvalidOperationException)
        {
            if (!request.IsCancellationRequested) SetAnswer(L("无法获取提示。请检查 OpenAI key、额度和网络。"));
        }
        finally
        {
            pending = null;
            hint.IsEnabled = true;
        }
    }

    public void EndSession()
    {
        pending?.Cancel();
        useAudio.IsChecked = false;
        audio.SetEnabled(false);
        problem.Clear();
        SetAnswer("");
    }
}
