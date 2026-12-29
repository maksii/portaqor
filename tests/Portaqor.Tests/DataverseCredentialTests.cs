using Azure.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Portaqor.Tests;

/// <summary>The adapter asks the configured identity for one environment and propagates the expiry and cancellation token.</summary>
public sealed class DataverseCredentialTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pages_and_jobs_use_the_selected_credential_for_each_environment(bool separate)
    {
        var builder = new PortaqorBuilder(new ServiceCollection());
        var pages = new Credential("pages");
        var jobs = new Credential("jobs");
        if (separate) builder.DataverseToken(pages, jobs);
        else builder.DataverseToken(pages);

        var source = Assert.Single(builder.TokenSources);
        foreach (var name in (string[])["main", "other"])
        {
            foreach (var purpose in new[] { DataversePurpose.Pages, DataversePurpose.Jobs })
            {
                var request = new DataverseTokenRequest(name, new Uri($"https://{name}.example.com"), purpose);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

                var token = await source(request, stop.Token);

                var expected = separate && purpose == DataversePurpose.Jobs ? jobs : pages;
                Assert.Equal(new DataverseToken(expected.Value, expected.Expires), token);
                Assert.Equal([$"https://{name}.example.com/.default"], expected.Request.Scopes);
                Assert.Equal(stop.Token, expected.Cancellation);
            }
        }
    }

    private sealed class Credential(string value) : TokenCredential
    {
        public string Value => value;

        public DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(10);

        public TokenRequestContext Request { get; private set; }

        public CancellationToken Cancellation { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            (Request, Cancellation) = (requestContext, cancellationToken);
            return ValueTask.FromResult(new AccessToken(Value, Expires));
        }
    }
}
