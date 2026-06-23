using System.Net.Http.Headers;
using System.Net.Http.Json;

public sealed class GhMailClient
{
    private readonly HttpClient _http;
    public GhMailClient(string baseUrl, string apiKey, HttpClient? http = null)
    {
        _http = http ?? new HttpClient();
        _http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public Task<HttpResponseMessage> SendAsync(object request, CancellationToken ct = default) =>
        _http.PostAsJsonAsync("v1/send", request, ct);

    public Task<HttpResponseMessage> SendBulkAsync(object request, CancellationToken ct = default) =>
        _http.PostAsJsonAsync("v1/send/bulk", request, ct);

    public Task<HttpResponseMessage> CreateCampaignAsync(object request, CancellationToken ct = default) =>
        _http.PostAsJsonAsync("v1/campaigns", request, ct);

    public Task<string> GetMessageAsync(string id, CancellationToken ct = default) =>
        _http.GetStringAsync($"v1/messages/{Uri.EscapeDataString(id)}", ct);
}
