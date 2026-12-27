If(
  !reviewBusy,
  Set(reviewOrderId, Blank());
  Set(reviewRequestId, Blank());
  Set(reviewReference, Blank());
  With(
    {
      orderKey: IfError(GUID(TrimEnds(OrderInput.Text)), Blank()),
      requestKey: If(
        IsBlank(TrimEnds(RequestInput.Text)),
        GUID(),
        IfError(GUID(TrimEnds(RequestInput.Text)), Blank())
      ),
      emptyKey: GUID("00000000-0000-0000-0000-000000000000")
    },
    If(
      IsBlank(orderKey) || orderKey = emptyKey || IsBlank(requestKey) || requestKey = emptyKey,
      Set(reviewMessage, "Check the order and request IDs."),
      Set(reviewOrderId, orderKey);
      Set(reviewRequestId, requestKey);
      Set(reviewMessage, "Ready to submit.")
    )
  )
)
