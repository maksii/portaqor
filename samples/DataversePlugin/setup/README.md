# Create the review action in your solution

Use [Install-SubmitReview.ps1](Install-SubmitReview.ps1) for the [model-driven command](../../power-platform/model-driven/README.md).
Skip this step if you only handle order creation. The script creates the Dataverse message and
its parameters. The [plug-in](../README.md) supplies the behavior.

## Before you start

- In your development environment, choose an **unmanaged** solution whose publisher prefix is
  `smp`. Use the solution's unique name. The sample expects an existing `smp_order` table.
- Choose an [existing execute privilege](https://learn.microsoft.com/power-apps/developer/data-platform/custom-api#secure-your-custom-api-by-requiring-a-privilege)
  held only by users allowed to request reviews. For example, use the Read privilege of
  `smp_order` only if every order reader may submit reviews. The plug-in separately checks
  read access to the specific order. The script checks the privilege name and leaves roles unchanged.
- Use PowerShell 7 with a Dataverse account that can read solution metadata and privileges
  and create custom APIs. The script accepts commercial environment URLs such as
  `https://yourorg.crm4.dynamics.com`. It refuses redirects.

## Preview and apply

From this directory, open PowerShell. Use your organization's sign-in process to obtain a
Dataverse access token as a `SecureString`. For example, with the
[Az.Accounts module](https://learn.microsoft.com/powershell/module/az.accounts/get-azaccesstoken)
installed, sign in to the environment's tenant and replace the example values below.

```powershell
Connect-AzAccount -Scope Process
$url = 'https://yourorg.crm4.dynamics.com'
$settings = @{
  EnvironmentUrl = $url
  Solution = 'ReviewSample'
  ExecutePrivilegeName = 'prvReadsmp_Order'
  AccessToken = (Get-AzAccessToken -ResourceUrl $url -AsSecureString).Token
}
./Install-SubmitReview.ps1 @settings
```

Match the privilege name exactly, including the capitalization of the table's schema name.
The example uses `smp_Order` whose logical name is `smp_order`.
Check the environment, solution and privilege in the preview. Only after approval, run
the following in the same session.

```powershell
./Install-SubmitReview.ps1 @settings -Apply
Remove-Variable settings
```

The [Web API request](https://learn.microsoft.com/power-apps/developer/data-platform/create-custom-api-with-code?tabs=webapi)
creates the global action `smp_SubmitReview` and all three parameters together. It requires
`OrderId` and `RequestId` as GUIDs and returns `Reference` as a string. It allows **Sync and Async**
processing steps and leaves the main plug-in type empty.

The script checks the saved action's settings, signature and solution membership. Repeating
the command leaves a matching action unchanged. If a partial or conflicting definition exists,
inspect it in the solution before proceeding. The script never updates or deletes existing
components. If creation times out, rerun the preview to check what Dataverse saved.

Register the [synchronous PostOperation step](../README.md#register-a-step) before enabling the command.
Without that step, the action can succeed without submitting a review or returning a reference.
Publish and transport the changes through your usual solution process.

## Offline check

Run `pwsh -NoProfile -File ./Test-SubmitReview.ps1` from this directory. The test substitutes
the Web API locally and needs no sign-in or Azure modules.
