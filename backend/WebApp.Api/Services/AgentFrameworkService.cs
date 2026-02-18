using Azure.AI.Agents.Persistent;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using System.Runtime.CompilerServices;
using WebApp.Api.Models;

namespace WebApp.Api.Services;

/// <summary>
/// Azure AI Foundry agent service using Classic Foundry (v1 Threads/Runs API).
/// </summary>
/// <remarks>
/// Uses PersistentAgentsClient from Azure.AI.Agents.Persistent 1.0.0.
/// Endpoint format: https://{AIFoundryResourceName}.services.ai.azure.com/api/projects/{ProjectName}
/// Agent ID format: asst_xxxxxxxxxxxx
/// Token audience: https://ai.azure.com/
/// </remarks>
public class AgentFrameworkService : IDisposable
{
    private readonly PersistentAgentsClient _agentsClient;
    private readonly string _agentId;
    private readonly ILogger<AgentFrameworkService> _logger;
    private AgentMetadataResponse? _cachedMetadata;
    private readonly SemaphoreSlim _agentLock = new(1, 1);
    private bool _disposed = false;
    private (int InputTokens, int OutputTokens, int TotalTokens)? _lastUsage;

    public AgentFrameworkService(
        IConfiguration configuration,
        ILogger<AgentFrameworkService> logger)
    {
        _logger = logger;

        var endpoint = configuration["AI_AGENT_ENDPOINT"]
            ?? throw new InvalidOperationException("AI_AGENT_ENDPOINT is not configured");

        _agentId = configuration["AI_AGENT_ID"]
            ?? throw new InvalidOperationException("AI_AGENT_ID is not configured");

        _logger.LogDebug(
            "Initializing AgentFrameworkService: endpoint={Endpoint}, agentId={AgentId}",
            endpoint,
            _agentId);

        TokenCredential credential;
        var environment = configuration["ASPNETCORE_ENVIRONMENT"] ?? "Production";

        if (environment == "Development")
        {
            _logger.LogInformation("Development: Using ChainedTokenCredential (AzureCli -> AzureDeveloperCli)");
            credential = new ChainedTokenCredential(
                new AzureCliCredential(),
                new AzureDeveloperCliCredential()
            );
        }
        else
        {
            _logger.LogInformation("Production: Using ManagedIdentityCredential (system-assigned)");
            credential = new ManagedIdentityCredential();
        }

        // endpoint format: https://{AIFoundryResourceName}.services.ai.azure.com/api/projects/{ProjectName}
        _agentsClient = new PersistentAgentsClient(endpoint, credential);
        _logger.LogInformation("PersistentAgentsClient initialized with endpoint: {Endpoint}", endpoint);
    }

    /// <summary>
    /// Create a new thread for the agent conversation (Classic Foundry v1).
    /// Returns the thread ID to be used as the conversation identifier.
    /// </summary>
    public async Task<string> CreateConversationAsync(string? firstMessage = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            _logger.LogInformation("Creating new agent thread");

            PersistentAgentThread thread = await _agentsClient.Threads.CreateThreadAsync(cancellationToken: cancellationToken);

            _logger.LogInformation("Created thread: {ThreadId}", thread.Id);
            return thread.Id;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Thread creation was cancelled");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create thread");
            throw;
        }
    }

    /// <summary>
    /// Streams agent response for a message using Threads/Runs API (Classic Foundry v1).
    /// Adds a user message to the thread then streams a run against the agent.
    /// </summary>
    public async IAsyncEnumerable<StreamChunk> StreamMessageAsync(
        string threadId,
        string message,
        List<string>? imageDataUris = null,
        List<FileAttachment>? fileDataUris = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _logger.LogInformation(
            "Streaming message to thread: {ThreadId}, ImageCount: {ImageCount}, FileCount: {FileCount}",
            threadId,
            imageDataUris?.Count ?? 0,
            fileDataUris?.Count ?? 0);

        if (string.IsNullOrWhiteSpace(message))
        {
            _logger.LogWarning("Attempted to stream empty message to thread {ThreadId}", threadId);
            throw new ArgumentException("Message cannot be null or whitespace", nameof(message));
        }

        // Build message content with optional text file attachments inlined
        var fullMessage = BuildMessageContent(message, fileDataUris);

        // Add user message to thread
        await _agentsClient.Messages.CreateMessageAsync(
            threadId,
            MessageRole.User,
            fullMessage,
            cancellationToken: cancellationToken);

        _logger.LogDebug("Added user message to thread {ThreadId}", threadId);

        // Stream the run
        var streamingResponse = _agentsClient.Runs.CreateRunStreamingAsync(
            threadId,
            _agentId,
            cancellationToken: cancellationToken);

        int inputTokens = 0, outputTokens = 0, totalTokens = 0;

        await foreach (StreamingUpdate update in streamingResponse.WithCancellation(cancellationToken))
        {
            if (update is MessageContentUpdate contentUpdate
                && !string.IsNullOrEmpty(contentUpdate.Text))
            {
                yield return StreamChunk.Text(contentUpdate.Text);
            }
            else if (update is RunUpdate runUpdate && update.UpdateKind == StreamingUpdateReason.RunCompleted)
            {
                var run = runUpdate.Value;
                if (run.Usage != null)
                {
                    inputTokens = (int)run.Usage.PromptTokens;
                    outputTokens = (int)run.Usage.CompletionTokens;
                    totalTokens = (int)run.Usage.TotalTokens;
                    _lastUsage = (inputTokens, outputTokens, totalTokens);
                    _logger.LogDebug(
                        "Run completed: input={Input}, output={Output}, total={Total}",
                        inputTokens, outputTokens, totalTokens);
                }
            }
            else if (update is RunUpdate failedRunUpdate && update.UpdateKind == StreamingUpdateReason.RunFailed)
            {
                var failedRun = failedRunUpdate.Value;
                var errorMsg = failedRun.LastError?.Message ?? "Run failed with unknown error";
                _logger.LogError("Run failed for thread {ThreadId}: {Error}", threadId, errorMsg);
                throw new InvalidOperationException($"Agent run failed: {errorMsg}");
            }
        }

        // Extract annotations from the last assistant message
        var annotations = await ExtractAnnotationsFromLastMessageAsync(threadId, cancellationToken);
        if (annotations.Count > 0)
        {
            _logger.LogInformation("Extracted {Count} annotations from last message", annotations.Count);
            yield return StreamChunk.WithAnnotations(annotations);
        }

        _logger.LogInformation("Completed streaming for thread: {ThreadId}", threadId);
    }

    /// <summary>
    /// Build the message content string, inlining any text file attachments.
    /// Images are not included (v1 Assistants API doesn't support vision in the same way).
    /// </summary>
    private static string BuildMessageContent(string message, List<FileAttachment>? fileAttachments)
    {
        if (fileAttachments == null || fileAttachments.Count == 0)
            return message;

        var sb = new System.Text.StringBuilder(message);

        foreach (var file in fileAttachments)
        {
            var dataUri = file.DataUri;
            var commaIndex = dataUri.IndexOf(',');
            if (commaIndex < 0) continue;

            var base64Data = dataUri[(commaIndex + 1)..];
            try
            {
                var bytes = Convert.FromBase64String(base64Data);
                var textContent = System.Text.Encoding.UTF8.GetString(bytes);
                sb.Append($"\n\n--- Content of {file.FileName} ---\n{textContent}\n--- End of {file.FileName} ---\n");
            }
            catch (FormatException)
            {
                // skip invalid attachments
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Extracts annotation information from the last assistant message in the thread (v1).
    /// </summary>
    private async Task<List<AnnotationInfo>> ExtractAnnotationsFromLastMessageAsync(
        string threadId,
        CancellationToken cancellationToken)
    {
        var annotations = new List<AnnotationInfo>();

        try
        {
            // Get the last assistant message from the thread
            Azure.AsyncPageable<PersistentThreadMessage> messagePages
                = _agentsClient.Messages.GetMessagesAsync(
                    threadId,
                    order: ListSortOrder.Descending,
                    cancellationToken: cancellationToken);

            PersistentThreadMessage? lastMessage = null;
            await foreach (var msg in messagePages)
            {
                lastMessage = msg;
                break; // only the first (most recent)
            }

            if (lastMessage == null || lastMessage.Role != MessageRole.Agent)
                return annotations;

            foreach (var content in lastMessage.ContentItems)
            {
                if (content is not MessageTextContent textContent)
                    continue;

                foreach (var annotation in textContent.Annotations)
                {
                    AnnotationInfo? info = annotation switch
                    {
                        MessageTextFileCitationAnnotation fileCitation => new AnnotationInfo
                        {
                            Type = "file_citation",
                            Label = fileCitation.FileId ?? "File",
                            FileId = fileCitation.FileId,
                            StartIndex = fileCitation.StartIndex,
                            EndIndex = fileCitation.EndIndex,
                            Quote = fileCitation.Quote
                        },
                        MessageTextFilePathAnnotation filePath => new AnnotationInfo
                        {
                            Type = "file_path",
                            Label = "Generated File",
                            FileId = filePath.FileId,
                            StartIndex = filePath.StartIndex,
                            EndIndex = filePath.EndIndex
                        },
                        MessageTextUriCitationAnnotation urlCitation => new AnnotationInfo
                        {
                            Type = "uri_citation",
                            Label = urlCitation.UriCitation?.Title ?? urlCitation.UriCitation?.Uri?.ToString() ?? "Source",
                            Url = urlCitation.UriCitation?.Uri?.ToString(),
                            StartIndex = urlCitation.StartIndex,
                            EndIndex = urlCitation.EndIndex
                        },
                        _ => null
                    };

                    if (info != null)
                        annotations.Add(info);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to extract annotations from thread {ThreadId}", threadId);
        }

        return annotations;
    }

    /// <summary>
    /// Get the agent metadata (name, description, etc.) for display in UI.
    /// Uses PersistentAgentsClient.GetAgentAsync() (Classic Foundry v1).
    /// </summary>
    public async Task<AgentMetadataResponse> GetAgentMetadataAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_cachedMetadata != null)
            return _cachedMetadata;

        await _agentLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedMetadata != null)
                return _cachedMetadata;

            _logger.LogInformation("Loading agent metadata: {AgentId}", _agentId);

            PersistentAgent agent = await _agentsClient.Administration.GetAgentAsync(_agentId, cancellationToken);

            // Convert IReadOnlyDictionary<string,string> metadata to Dictionary
            Dictionary<string, string>? metadata = agent.Metadata?.Count > 0
                ? new Dictionary<string, string>(agent.Metadata)
                : null;

            List<string>? starterPrompts = ParseStarterPrompts(metadata);

            _cachedMetadata = new AgentMetadataResponse
            {
                Id = _agentId,
                Object = "agent",
                CreatedAt = agent.CreatedAt.ToUnixTimeSeconds(),
                Name = agent.Name ?? "AI Assistant",
                Description = agent.Description,
                Model = agent.Model ?? string.Empty,
                Instructions = agent.Instructions ?? string.Empty,
                Metadata = metadata,
                StarterPrompts = starterPrompts
            };

            _logger.LogInformation(
                "Loaded agent metadata: name={Name}, model={Model}",
                agent.Name, agent.Model);

            return _cachedMetadata;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load agent metadata: {AgentId}", _agentId);
            throw;
        }
        finally
        {
            _agentLock.Release();
        }
    }

    /// <summary>
    /// Parse starter prompts from agent metadata.
    /// Azure AI Foundry stores starter prompts as newline-separated text in the "starterPrompts" metadata key.
    /// </summary>
    private List<string>? ParseStarterPrompts(Dictionary<string, string>? metadata)
    {
        if (metadata == null)
            return null;

        if (!metadata.TryGetValue("starterPrompts", out var starterPromptsValue))
            return null;

        if (string.IsNullOrWhiteSpace(starterPromptsValue))
            return null;

        var prompts = starterPromptsValue
            .Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        if (prompts.Count > 0)
        {
            _logger.LogDebug("Parsed {Count} starter prompts from agent metadata", prompts.Count);
            return prompts;
        }

        return null;
    }

    /// <summary>
    /// Get basic agent info string (for debugging).
    /// </summary>
    public async Task<string> GetAgentInfoAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var metadata = await GetAgentMetadataAsync(cancellationToken);
        return metadata.Name ?? _agentId;
    }

    /// <summary>
    /// Get token usage from the last streaming response.
    /// </summary>
    public (int InputTokens, int OutputTokens, int TotalTokens)? GetLastUsage() => _lastUsage;

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _agentLock.Dispose();
            _logger.LogDebug("AgentFrameworkService disposed");
        }
    }
}
