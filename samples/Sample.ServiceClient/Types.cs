using System.ComponentModel.DataAnnotations;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Client;

namespace Sample.Sdk;

/// <summary>What the page sends.</summary>
public sealed record CaseComment(Guid CaseId, [StringLength(2000, MinimumLength = 1)] string Text);

/// <summary>What the page gets back.</summary>
public sealed record AddedComment(Guid Id, string? CaseTitle);

// Early-bound classes, written by hand to keep the sample short. "pac modelbuilder build" generates them from a real environment.

[EntityLogicalName("smp_case")]
public sealed class SupportCase() : Entity("smp_case")
{
    public string? Title => GetAttributeValue<string>("smp_title");
}

[EntityLogicalName("smp_comment")]
public sealed class SupportComment() : Entity("smp_comment")
{
    public string? Name { set => this["smp_name"] = value; }
    public string? Text { set => this["smp_text"] = value; }
    public EntityReference? Case { set => this["smp_caseid"] = value; }
}
