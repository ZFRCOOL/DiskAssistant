using System.Net.Http;
using System.IO;
using System.Windows;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public sealed class AiConnection
{
    public string BaseUrl { get; set; } = AiExplanationService.DefaultBaseUrl;
    public string Model { get; set; } = AiExplanationService.DefaultModel;
    public string ApiKey { get; set; } = "";
}

public partial class AiExplanationDialog : Window
{
    private readonly AiConnection connection;
    private readonly AiExplanationService service;
    private readonly HttpClient? ownedClient;
    private CancellationTokenSource? requestCancellation;
    private bool sending;
    internal Task CurrentRequest { get; private set; } = Task.CompletedTask;
    public string? Explanation { get; private set; }

    public AiExplanationDialog(Window owner, string target, string evidence, AiConnection connection, AiExplanationService? service = null)
    {
        InitializeComponent();
        Owner = owner;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        this.connection = connection;
        if (service == null)
        {
            ownedClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(90) };
            service = new AiExplanationService(ownedClient);
        }
        this.service = service;
        Target.Text = target;
        Evidence.Text = evidence;
        BaseUrl.Text = connection.BaseUrl;
        Model.ItemsSource = new[] { "deepseek-flash", "deepseek-v4-pro" };
        Model.Text = connection.Model;
        ApiKey.Password = connection.ApiKey;
        Closed += (_, _) => { requestCancellation?.Cancel(); ownedClient?.Dispose(); };
    }

    private void OnSend(object sender, RoutedEventArgs e)
    {
        if (sending) { requestCancellation?.Cancel(); return; }
        CurrentRequest = SendAsync();
    }

    private async Task SendAsync()
    {
        if (!AiExplanationService.TryGetEndpoint(BaseUrl.Text, out _)) { Status.Text = "请填写 HTTPS API 基础地址，本机服务可使用 HTTP。"; return; }
        if (string.IsNullOrWhiteSpace(Model.Text)) { Status.Text = "请填写模型名称。"; return; }
        if (string.IsNullOrWhiteSpace(ApiKey.Password)) { Status.Text = "请填写 DeepSeek API 密钥。"; return; }
        connection.BaseUrl = BaseUrl.Text.Trim(); connection.Model = Model.Text.Trim(); connection.ApiKey = ApiKey.Password.Trim();
        requestCancellation?.Dispose();
        requestCancellation = new CancellationTokenSource();
        sending = true;
        Explanation = null;
        Answer.Text = "";
        BaseUrl.IsEnabled = Model.IsEnabled = ApiKey.IsEnabled = false;
        SendButton.Content = "停止请求";
        Status.Text = "正在请求 AI 解释…";
        try
        {
            var answer = await service.ExplainAsync(connection.BaseUrl, connection.Model, connection.ApiKey, Evidence.Text, requestCancellation.Token);
            if (requestCancellation.IsCancellationRequested || !IsVisible) return;
            Explanation = answer;
            Answer.Text = answer;
            ContentTabs.SelectedIndex = 1;
            Status.Text = "AI 建议已生成，请结合本地检查依据和个人需求决定。";
        }
        catch (OperationCanceledException) { Status.Text = requestCancellation.IsCancellationRequested ? "请求已停止，可重新发送。" : "请求超时，请检查服务或稍后重试。"; }
        catch (HttpRequestException) { Status.Text = "连接失败，请检查网络和服务地址。"; }
        catch (IOException) { Status.Text = "接收回复时连接中断，请稍后重试。"; }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException) { Status.Text = error.Message; }
        finally
        {
            sending = false;
            BaseUrl.IsEnabled = Model.IsEnabled = ApiKey.IsEnabled = true;
            SendButton.Content = "发送并解释";
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
