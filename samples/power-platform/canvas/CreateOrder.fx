With(
  {
    numberToCreate: TrimEnds(OrderNumber),
    accountKey: IfError(GUID(TrimEnds(AccountGuid)), Blank())
  },
  If(
    IsBlank(numberToCreate) || IsBlank(accountKey) || accountKey = GUID("00000000-0000-0000-0000-000000000000"),
    {CreatedNumber: ""},
    With(
      {parentAccount: IfError(LookUp(Accounts, accountid = accountKey), Blank())},
      If(
        IsBlank(parentAccount.accountid),
        {CreatedNumber: ""},
        IfError(
          Collect(smp_order, {smp_number: numberToCreate, smp_accountid: parentAccount}),
          {CreatedNumber: ""},
          {CreatedNumber: numberToCreate}
        )
      )
    )
  )
)
