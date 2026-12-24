namespace Novelist.Contracts.App;

public sealed record RerankConfigPayload(
    string Provider = "off",
    int Candidates = 30,
    int TimeoutSeconds = 10,
    string ModelDirectory = "",
    string Endpoint = "",
    string Model = "",
    string ApiKey = "",
    bool AllowOnline = false,
    int ReturnCount = 5)
{
    public override string ToString() => $"Rerank({Provider}, {Candidates})";
}
