namespace EnterpriseRag.Application.Common;

/// <summary>
/// A document could not be turned into text. <see cref="ReasonCode"/> is <see cref="FailureReasonCodes.NoText"/> or
/// <see cref="FailureReasonCodes.ExtractionFailed"/>; the message is the code only (never document text, never a parser
/// message), and no inner exception is attached so nothing downstream can log content by accident.
/// </summary>
public sealed class DocumentProcessingException(string reasonCode) : Exception(reasonCode)
{
    public string ReasonCode { get; } = reasonCode;
}
