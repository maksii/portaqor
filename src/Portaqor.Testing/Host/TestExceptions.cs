using System.Net;
using System.Text.Json;

namespace Portaqor.Testing;

/// <summary>What a test expected did not happen.</summary>
public sealed class PortaqorTestException : Exception
{
    /// <summary>Only for serializers and the like.</summary>
    public PortaqorTestException() { }

    /// <summary>With the reason.</summary>
    public PortaqorTestException(string message) : base(message) { }

    /// <summary>With the reason and its cause.</summary>
    public PortaqorTestException(string message, Exception? innerException) : base(message, innerException) { }
}

/// <summary>The host refused a request of a page.</summary>
public sealed class PageException : Exception
{
    internal PageException(HttpStatusCode status, string body) : base($"The page got {(int)status}: {body}")
    {
        Status = status;
        try
        {
            Problem = JsonElement.Parse(body);
        }
        catch (JsonException)
        {
            // Something before the product answered, and the message has its text.
        }

        Code = Problem.ValueKind is JsonValueKind.Object && Problem.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    /// <summary>The status of the response.</summary>
    public HttpStatusCode Status { get; }

    /// <summary>The code that a page sees, such as <c>denied</c>. Null when the answer has none.</summary>
    public string? Code { get; }

    /// <summary>The whole answer, with members such as <c>errors</c>, <c>reason</c> and <c>details</c>.</summary>
    public JsonElement Problem { get; }
}
