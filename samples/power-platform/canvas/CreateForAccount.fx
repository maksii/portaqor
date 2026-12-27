Set(
  createdNumber,
  If(
    IsBlank(AccountPicker.Selected.accountid),
    "",
    IfError(
      Text(Environment.smp_CreateOrder({
        OrderNumber: NumberInput.Text,
        AccountGuid: Text(AccountPicker.Selected.accountid)
      }).CreatedNumber),
      ""
    )
  )
)
