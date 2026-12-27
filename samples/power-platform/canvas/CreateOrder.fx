With(
  {numberToCreate: TrimEnds(OrderNumber)},
  If(
    IsBlank(numberToCreate),
    {CreatedNumber: ""},
    IfError(
      Collect(smp_order, {smp_number: numberToCreate}),
      {CreatedNumber: ""},
      {CreatedNumber: numberToCreate}
    )
  )
)
