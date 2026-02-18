namespace WebApp.Api.Models;

public record ChatRequest
{
    public required string Message { get; init; }
    /// <summary>
    /// Thread ID for continuing an existing conversation (Classic Foundry v1 Threads API).
    /// </summary>
    public string? ThreadId { get; init; }
    /// <summary>
    /// Base64-encoded image data URIs (e.g., data:image/png;base64,iVBORw0KG...)
    /// Images are sent inline with the message, no file upload needed.
    /// </summary>
    public List<string>? ImageDataUris { get; init; }
    /// <summary>
    /// File attachments with metadata (filename, MIME type, base64 data).
    /// Supports documents like PDF, DOCX, TXT, etc.
    /// </summary>
    public List<FileAttachment>? FileDataUris { get; init; }
}

/// <summary>
/// Represents a file attachment with metadata for document upload.
/// </summary>
public record FileAttachment
{
    /// <summary>
    /// Base64 data URI (e.g., data:application/pdf;base64,...)
    /// </summary>
    public required string DataUri { get; init; }
    /// <summary>
    /// Original filename with extension
    /// </summary>
    public required string FileName { get; init; }
    /// <summary>
    /// MIME type (e.g., application/pdf, application/vnd.openxmlformats-officedocument.wordprocessingml.document)
    /// </summary>
    public required string MimeType { get; init; }
}
