If(
  !reviewBusy && !IsBlank(reviewRequestId) && IsBlank(reviewReference),
  Set(reviewBusy, true);
  Set(reviewMessage, "Submitting…");
  With(
    {
      receipt: IfError(
        Text(Environment.smp_SubmitReview({
          OrderId: reviewOrderId,
          RequestId: reviewRequestId
        }).Reference),
        ""
      )
    },
    Set(reviewReference, If(IsMatch(receipt, "[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}"), receipt, Blank()))
  );
  Set(
    reviewMessage,
    If(
      IsBlank(reviewReference),
      "Unconfirmed. Check access and connectivity. Submit again to retry this request.",
      "Accepted. Reference " & reviewReference
    )
  );
  Set(reviewBusy, false)
)
