using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using RobotMissionMS.Api.Development;
using RobotMissionMS.Business.Features.Plans.DTOs;
using RobotMissionMS.Business.Features.Plans.Services;

namespace RobotMissionMS.Api.Ai;

/// <summary>POST /plan of the AI scheduler. Every failure gives null, so planning falls back (contracts/ai-api.md).</summary>
public sealed class HttpAiScheduler(HttpClient http, IOptions<AiOptions> options, DevelopmentFixtureState development, ILogger<HttpAiScheduler> logger) : IAiScheduler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly AiOptions settings = options.Value;

    public bool Enabled => !string.IsNullOrWhiteSpace(settings.BaseUrl);

    public async Task<AiPlanReply?> PlanAsync(AiPlanRequest request, CancellationToken cancellationToken = default)
    {
        if (!Enabled) return null;
        // aiDown of /dev/state (scenario E3) stands for an AI that does not answer.
        if (development.Get().AiDown)
        {
            logger.LogWarning("AI scheduler is marked down in /dev/state; the fallback plans.");
            return null;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            using var response = await http.PostAsJsonAsync(settings.BaseUrl!.TrimEnd('/') + "/plan", request, Json, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("AI scheduler answered {Status}; the fallback plans.", (int)response.StatusCode);
                return null;
            }
            var reply = await response.Content.ReadFromJsonAsync<AiPlanReply>(Json, timeout.Token);
            if (reply?.Plans is null)
            {
                logger.LogWarning("AI scheduler answered without plans; the fallback plans.");
                return null;
            }
            logger.LogInformation("AI scheduler planned {Trips} trips for {Tasks} missions in {ElapsedMs} ms.", reply.Plans.Count, request.Tasks.Count, reply.Meta?.ElapsedMs);
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("AI scheduler did not answer within {Seconds} s; the fallback plans.", settings.TimeoutSeconds);
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            logger.LogWarning("AI scheduler could not be used ({Error}); the fallback plans.", exception.Message);
            return null;
        }
    }
}
