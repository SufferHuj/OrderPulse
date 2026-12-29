using System.Net;
using OrderPulse.QaFramework.Security;

namespace OrderPulse.QaFramework.Http;

public abstract class QaApiException : Exception
{
    protected QaApiException(string maskedMessage)
        : base(maskedMessage)
    {
    }
}

public sealed class UnexpectedStatusException : QaApiException
{
    public HttpStatusCode ActualStatus { get; }
    public IReadOnlyList<HttpStatusCode> ExpectedStatuses { get; }
    public string MaskedUrl { get; }
    public string MaskedResponseBody { get; }

    public UnexpectedStatusException(
        HttpStatusCode actualStatus,
        IReadOnlyList<HttpStatusCode> expectedStatuses,
        string rawUrl,
        string rawResponseBody,
        SecretMasker masker)
        : base(BuildMessage(actualStatus, expectedStatuses, rawUrl, rawResponseBody, masker))
    {
        ActualStatus = actualStatus;
        ExpectedStatuses = expectedStatuses;
        MaskedUrl = masker.MaskText(rawUrl);
        MaskedResponseBody = masker.MaskJsonOrText(rawResponseBody);
    }

    private static string BuildMessage(
        HttpStatusCode actualStatus,
        IReadOnlyList<HttpStatusCode> expectedStatuses,
        string rawUrl,
        string rawResponseBody,
        SecretMasker masker)
    {
        var expectedText = string.Join(", ", expectedStatuses.Select(s => $"{(int)s} ({s})"));
        var maskedUrl = masker.MaskText(rawUrl);
        var maskedBody = masker.MaskJsonOrText(rawResponseBody);
        return $"Expected HTTP [{expectedText}] from '{maskedUrl}', but received {(int)actualStatus} ({actualStatus}). Body: {maskedBody}";
    }
}

public sealed class ContractValidationException : QaApiException
{
    public string ContractName { get; }
    public IReadOnlyList<string> ValidationErrors { get; }
    public string MaskedResponseBody { get; }

    public ContractValidationException(
        string contractName,
        IReadOnlyList<string> errors,
        string rawResponseBody,
        SecretMasker masker)
        : base(BuildMessage(contractName, errors, rawResponseBody, masker))
    {
        ContractName = contractName;
        ValidationErrors = errors.Select(masker.MaskText).ToList();
        MaskedResponseBody = masker.MaskJsonOrText(rawResponseBody);
    }

    private static string BuildMessage(
        string contractName,
        IReadOnlyList<string> errors,
        string rawResponseBody,
        SecretMasker masker)
    {
        var maskedErrors = string.Join("; ", errors.Select(masker.MaskText));
        var maskedBody = masker.MaskJsonOrText(rawResponseBody);
        return $"Contract validation failed for '{contractName}': [{maskedErrors}]. Body: {maskedBody}";
    }
}
