using System.Net;
using System.Text;
using System.Text.Json;
using DiskAssistant.Core;

internal static class AiExplanationTests
{
    public static async Task Run(Action<bool, string> check, ScanNode node, FileInspection inspection)
    {
        var evidence = AiExplanationService.BuildEvidence(node, inspection, true);
        using var evidenceJson = JsonDocument.Parse(evidence);
        check(evidenceJson.RootElement.GetProperty("ScanCanceled").GetBoolean(), "AI 证据保留扫描中止状态");
        check(evidence.Contains("Uncertainty") && !evidence.Contains("test-api-key"), "AI 证据包含未知事项并独立于密钥");
        using var handler = new ResponseHandler();
        using var http = new HttpClient(handler);
        var service = new AiExplanationService(http);
        handler.Reply = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"建议保留并检查引用。\"}}]}";
        var answer = await service.ExplainAsync("https://api.deepseek.com", "deepseek-flash", "test-api-key", evidence, CancellationToken.None);
        check(answer == "建议保留并检查引用。" && handler.Uri?.AbsolutePath == "/chat/completions", "解析 DeepSeek 解释并调用正确入口");
        using var sent = JsonDocument.Parse(handler.Body!);
        check(handler.Bearer == "test-api-key" && sent.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() == evidence, "密钥进入授权头且发送证据与预览一致");
        check(sent.RootElement.GetProperty("thinking").GetProperty("type").GetString() == "disabled", "简短解释明确指定非思考模式以留出回复长度");
        check(sent.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!.Contains("不可信"), "文件证据作为不可信数据传入模型");
        handler.Status = HttpStatusCode.Unauthorized;
        handler.Reply = "secret-server-detail";
        try { await service.ExplainAsync("https://api.deepseek.com", "deepseek-flash", "test-api-key", evidence, CancellationToken.None); check(false, "认证失败应抛出"); }
        catch (InvalidOperationException e) { check(e.Message.Contains("密钥") && !e.Message.Contains("secret-server-detail"), "认证错误给出可操作信息"); }
        handler.Status = HttpStatusCode.OK;
        handler.Reply = "{\"choices\":[{\"message\":{\"content\":\"\"}}]}";
        try { await service.ExplainAsync("https://api.deepseek.com", "deepseek-flash", "test-api-key", evidence, CancellationToken.None); check(false, "空回复应拒绝"); }
        catch (InvalidOperationException) { check(true, "空回复显示可重试错误"); }
        try { await service.ExplainAsync("https://api.deepseek.com", "deepseek-flash", "test-api-key", evidence, new CancellationToken(true)); check(false, "取消应停止"); }
        catch (OperationCanceledException) { check(true, "AI 请求响应取消"); }
        check(!AiExplanationService.TryGetEndpoint("http://example.com", out _), "远程服务地址要求 HTTPS");
        check(AiExplanationService.TryGetEndpoint("http://localhost:11434/v1", out var endpoint) && endpoint!.AbsolutePath == "/v1/chat/completions", "兼容本机服务与版本路径");
        check(!AiExplanationService.TryGetEndpoint("https://user:password@example.com", out _), "地址中的凭据通过专用密码框提供");
        handler.Status = HttpStatusCode.OK;
        handler.Reply = "not-json";
        try { await service.ExplainAsync("https://api.deepseek.com", "deepseek-flash", "test-api-key", evidence, CancellationToken.None); check(false, "无效 JSON 应拒绝"); }
        catch (InvalidOperationException) { check(true, "无效响应进入可重试错误"); }
        handler.Stall = true;
        var timedService = new AiExplanationService(http, TimeSpan.FromMilliseconds(50));
        try { await timedService.ExplainAsync("https://api.deepseek.com", "deepseek-flash", "test-api-key", evidence, CancellationToken.None); check(false, "正文停滞应超时"); }
        catch (OperationCanceledException) { check(true, "响应头后正文停滞也受总超时限制"); }
    }

    private sealed class ResponseHandler : HttpMessageHandler
    {
        public string Reply = "";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public Uri? Uri;
        public string? Body;
        public string? Bearer;
        public bool Stall;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Uri = request.RequestUri;
            Body = await request.Content!.ReadAsStringAsync(token);
            Bearer = request.Headers.Authorization?.Parameter;
            return new(Status) { Content = Stall ? new StreamContent(new StalledStream()) : new StringContent(Reply, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
