using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Portaqor;

namespace Sample.Cases;

/// <summary>For visitors who are not signed in: the status of one case, for somebody who knows its number and postcode.</summary>
public sealed class PublicStatusModule : IPortaqorModule
{
    public void Register(PortaqorBuilder p)
    {
        // The limit for one case number makes guessing a postcode slow.
        var limits = new PublicLimits(BodyKb: 4, Seconds: 10, PerAddressPerMinute: 10, PerReferencePerHour: 5);

        p.Operation<StatusQuestion, CaseStatus>("case.status").OnRecord("smp_case", Privilege.Read).Allow(Rule.Custom<NumberAndPostcode>())
            .Public(limits, input => input.CaseNumber).BotCheck<PersonCheck>(input => input.Captcha).Reads("smp_title", "statuscode").ReadOnly()
            .Handle((context, _, cancellationToken) => context.Record.ReadAsync<CaseStatus>(cancellationToken));

        p.Job<StatusQuestion, CaseStatus>("case.report").OnRecord("smp_case", Privilege.Read).Allow(Rule.Custom<NumberAndPostcode>())
            .Public(limits, input => input.CaseNumber).BotCheck<PersonCheck>(input => input.Captcha).Reads("smp_title", "statuscode").StartableByPages()
            .Handle((context, _, cancellationToken) => context.StepAsync("read", (_, stop) => context.Record.ReadAsync<CaseStatus>(stop), cancellationToken));
    }
}

/// <summary>A visitor knows the number and the postcode of one case. Everything else is refused, also when two cases would fit.</summary>
public sealed class NumberAndPostcode : IAccessEvaluator
{
    public async Task<AccessAnswer> EvaluateAsync(AccessQuestion question, CancellationToken cancellationToken)
    {
        var asked = (StatusQuestion)question.Input!;
        var query = FetchQuery.From("smp_case").Select("smp_caseid")
            .Where("smp_number", Comparison.Equal, asked.CaseNumber).Where("smp_postcode", Comparison.Equal, asked.Postcode);
        var found = await question.AsApplication("find the case of a visitor").QueryAsync<Row>(query, new PageRequest(Size: 2), cancellationToken);
        return found.Items is [var only] ? AccessAnswer.AllowOnly(only.Id) : AccessAnswer.Deny("No single case fits.");
    }
}

/// <summary>Stands in for a real CAPTCHA: the word <c>person</c>. A real check asks the provider about the answer of the visitor.</summary>
public sealed class PersonCheck : IBotCheck
{
    public Task<bool> PassesAsync(string answer, AccessQuestion question, CancellationToken cancellationToken) => Task.FromResult(answer == "person");
}

public sealed record StatusQuestion([StringLength(20)] string CaseNumber, [StringLength(12)] string Postcode, string? Captcha = null);

public sealed record CaseStatus([property: JsonPropertyName("smp_title")] string? Title, [property: JsonPropertyName("statuscode@label")] string? Status);
