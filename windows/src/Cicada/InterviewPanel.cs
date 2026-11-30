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
    readonly TextBlock status, result, capture;
    readonly CheckBox useAudio;
    readonly Button hint;
    CancellationTokenSource? pending;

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
        status = Ui.Helper("");
        result = Ui.Text("");
        capture = Ui.Helper("");
        capture.Visibility = Visibility.Collapsed;
        var body = Ui.Stack(10, capture, useAudio,
            Ui.Helper(L("请求提示时，所选内容将发送给 OpenAI。")),
            Ui.Helper(L("题目或代码（可选）")), problem, Ui.Spread(hint, Ui.Helper(Shortcut)), status, result);
        body.Margin = new Thickness(16);
        Content = body;

        SourceInitialized += (_, _) =>
        {
            if (Native.SetCaptureVisible(this, visible: false)) return;
            capture.Text = L("Windows 没能把这个窗口从屏幕共享里藏起来，对方可能看得到。");
            capture.Visibility = Visibility.Visible;
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => EndSession();
    }

    public async Task RequestHint()
    {
        if (pending is not null) return;
        if (app.Ling.FirstPartyOpenAIKey() is null)
        {
            status.Text = L("请在 AI 服务设置中保存 OpenAI key。");
            return;
        }

        var sessionId = useAudio.IsChecked == true && app.Listen.Listening ? app.Listen.SessionId : null;
        short[] pcm = sessionId is null ? [] : audio.Snapshot();
        var transcript = app.Store.RecentOriginals(sessionId);
        var question = problem.Text.Trim();
        if (pcm.Length == 0 && transcript.Length == 0 && question.Length == 0)
        {
            status.Text = L("粘贴题目，或开启通话并等待对方说话。");
            return;
        }

        using var request = new CancellationTokenSource();
        pending = request;
        status.Text = L("正在获取提示…");
        result.Text = "";
        hint.IsEnabled = false;
        try
        {
            var text = await app.Ling.InterviewHint(pcm, transcript, question, request.Token);
            if (!request.IsCancellationRequested) { status.Text = ""; result.Text = text; }
        }
        catch (OperationCanceledException)
        {
            if (!request.IsCancellationRequested) status.Text = L("OpenAI 响应超时，请重试。");
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or InvalidDataException or JsonException or LingException or KeyNotFoundException or InvalidOperationException)
        {
            if (!request.IsCancellationRequested) status.Text = L("无法获取提示。请检查 OpenAI key、额度和网络。");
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
        status.Text = result.Text = "";
    }
}
