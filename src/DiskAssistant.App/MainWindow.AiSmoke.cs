using System.Net;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using DiskAssistant.Core;

namespace DiskAssistant.App;

public partial class MainWindow
{
    private void VerifyAiDialog(ScanNode node, string output)
    {
        if (selectedInspection == null) throw new InvalidOperationException("深入检查结果缺失");
        var evidence = AiExplanationService.BuildEvidence(node, selectedInspection, false);
        using var handler = new AiSmokeHandler();
        using var client = new HttpClient(handler);
        var dialog = new AiExplanationDialog(this, node.Path, evidence,
            new AiConnection { ApiKey = "smoke-test-key" }, new AiExplanationService(client));
        Exception? failure = null;
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                var preview = (TextBox)dialog.FindName("Evidence");
                if (preview.Text != evidence || !preview.Text.Contains(node.Name)) throw new InvalidOperationException("AI 证据预览检查失败");
                ((Button)dialog.FindName("SendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await dialog.CurrentRequest;
                if (dialog.Explanation != "这是受控界面验证回复，请确认文件用途后再决定。" || handler.Requests != 1)
                    throw new InvalidOperationException("AI 回复显示检查失败");
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                SavePreview((FrameworkElement)dialog.Content, Path.Combine(output, "ai-explanation.png"));
                handler.Status = HttpStatusCode.Unauthorized;
                ((ComboBox)dialog.FindName("Model")).Text = "deepseek-v4-pro";
                ((Button)dialog.FindName("SendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await dialog.CurrentRequest;
                if (dialog.Explanation != null || !((TextBlock)dialog.FindName("Status")).Text.Contains("密钥"))
                    throw new InvalidOperationException("AI 重试失败后旧回答处理失败");
                handler.Stall = true;
                ((Button)dialog.FindName("SendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ((Button)dialog.FindName("SendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await dialog.CurrentRequest;
                if (!((TextBlock)dialog.FindName("Status")).Text.Contains("已停止"))
                    throw new InvalidOperationException("AI 界面取消请求失败");
            }
            catch (Exception error) { failure = error; }
            finally { dialog.Close(); }
        };
        dialog.ShowDialog();
        if (failure != null) throw failure;
    }

    private sealed class AiSmokeHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public HttpStatusCode Status = HttpStatusCode.OK;
        public bool Stall;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests++;
            if (Stall) await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"这是受控界面验证回复，请确认文件用途后再决定。\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8, "application/json")
            };
        }
    }
}
