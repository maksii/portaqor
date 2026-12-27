#requires -Version 7.0
[CmdletBinding()]
param(
  [Parameter(Mandatory)]
  [ValidatePattern('\Ahttps://[a-zA-Z0-9-]+\.crm[0-9]*\.dynamics\.com/?\z')]
  [string] $EnvironmentUrl,
  [Parameter(Mandatory)]
  [ValidatePattern('\A[a-zA-Z][a-zA-Z0-9_]*\z')]
  [string] $Solution,
  [Parameter(Mandatory)]
  [ValidatePattern('\A[a-zA-Z][a-zA-Z0-9_]*\z')]
  [string] $ExecutePrivilegeName,
  [Parameter(Mandatory)]
  [securestring] $AccessToken,
  [switch] $Apply
)

$ErrorActionPreference = 'Stop'
$root = $EnvironmentUrl.TrimEnd('/') + '/api/data/v9.2/'
$http = @{
  Authentication = 'Bearer'
  Token = $AccessToken
  MaximumRedirection = 0
  Headers = @{ Accept = 'application/json'; 'OData-Version' = '4.0'; 'OData-MaxVersion' = '4.0' }
}

function Get-Rows([string] $Query) {
  try {
    $response = Invoke-RestMethod @http -Method Get -Uri ($root + $Query)
  } catch {
    throw "Dataverse could not read $($Query.Split('?')[0]). Check the URL, token and permissions."
  }
  if ($response.value -isnot [array] -or $response.PSObject.Properties['@odata.nextLink']) {
    throw 'Dataverse returned an incomplete result.'
  }
  $response.value
}

function Get-ReviewAction {
  $fields = 'customapiid,uniquename,bindingtype,boundentitylogicalname,allowedcustomprocessingsteptype,' +
    'executeprivilegename,isfunction,isprivate,workflowsdkstepenabled,_plugintypeid_value,ismanaged,statecode'
  $expand = 'CustomAPIRequestParameters($select=uniquename,type,isoptional,statecode),' +
    'CustomAPIResponseProperties($select=uniquename,type,statecode)'
  Get-Rows "customapis?`$select=$fields&`$expand=$expand&`$filter=uniquename eq 'smp_SubmitReview'"
}

$solutions = @(Get-Rows ("solutions?`$select=solutionid,uniquename,ismanaged&`$filter=uniquename eq '$Solution'" +
  '&$expand=publisherid($select=customizationprefix)'))
if ($solutions.Count -ne 1 -or $solutions[0].uniquename -cne $Solution -or
    $solutions[0].ismanaged -ne $false -or $solutions[0].publisherid.customizationprefix -cne 'smp') {
  throw 'Choose an existing unmanaged solution with publisher prefix smp. Match the unique name exactly.'
}
$solutionId = [guid]$solutions[0].solutionid
if ($solutionId -eq [guid]::Empty) { throw 'Missing solution ID.' }
$privileges = @(Get-Rows "privileges?`$select=name&`$filter=name eq '$ExecutePrivilegeName'")
if ($privileges.Count -ne 1 -or $privileges[0].name -cne $ExecutePrivilegeName) {
  throw 'Choose an existing Dataverse privilege. Match its name exactly.'
}

$actions = @(Get-ReviewAction)
if ($actions.Count -eq 0) {
  if (!$Apply) {
    return "Would create smp_SubmitReview in $Solution on $EnvironmentUrl requiring $ExecutePrivilegeName."
  }

  # Create all related rows in one request. Never patch an existing message or register main logic.
  $body = @{
    uniquename = 'smp_SubmitReview'
    name = 'smp_SubmitReview'
    displayname = 'Submit order for review'
    description = 'Request a review of a saved order through Portaqor.'
    bindingtype = 0 # Global
    allowedcustomprocessingsteptype = 2 # Sync and Async
    executeprivilegename = $ExecutePrivilegeName
    isfunction = $false
    isprivate = $false
    workflowsdkstepenabled = $false
    iscustomizable = @{ Value = $false }
    CustomAPIRequestParameters = @(
      foreach ($parameter in 'OrderId', 'RequestId') {
        @{
          uniquename = $parameter
          name = "smp_SubmitReview.$parameter"
          displayname = $parameter
          description = if ($parameter -eq 'OrderId') { 'ID of the saved order.' } else { 'Unique request ID. Reuse it when retrying the same submission.' }
          type = 12 # Guid
          isoptional = $false
          iscustomizable = @{ Value = $false }
        }
      }
    )
    CustomAPIResponseProperties = @(
      @{
        uniquename = 'Reference'
        name = 'smp_SubmitReview.Reference'
        displayname = 'Reference'
        description = 'Portaqor receipt reference for the submission.'
        type = 10 # String
        iscustomizable = @{ Value = $false }
      }
    )
  } | ConvertTo-Json -Depth 6

  $http.Headers['MSCRM.SolutionUniqueName'] = $Solution
  try {
    $null = Invoke-RestMethod @http -Method Post -Uri ($root + 'customapis') -ContentType 'application/json' -Body $body
  } catch {
    throw 'Creation could not be confirmed. Check the solution and rerun without -Apply.'
  }
  $http.Headers.Remove('MSCRM.SolutionUniqueName')
  $actions = @(Get-ReviewAction)
}

if ($actions.Count -ne 1) { throw 'Expected exactly one smp_SubmitReview. Check the solution before continuing.' }
$action = $actions[0]
if ($action.uniquename -cne 'smp_SubmitReview' -or $action.ismanaged -ne $false -or $action.statecode -ne 0 -or
    $action.bindingtype -ne 0 -or $action.allowedcustomprocessingsteptype -ne 2 -or
    $action.executeprivilegename -cne $ExecutePrivilegeName -or $action.isfunction -ne $false -or
    $action.isprivate -ne $false -or $action.workflowsdkstepenabled -ne $false -or
    ($action.PSObject.Properties['boundentitylogicalname'] -and $action.boundentitylogicalname) -or
    ($action.PSObject.Properties['_plugintypeid_value'] -and $action._plugintypeid_value)) {
  throw 'Existing smp_SubmitReview has different action settings. Review it manually.'
}
$parameters = $action.CustomAPIRequestParameters
$result = $action.CustomAPIResponseProperties
if ($parameters.Count -ne 2 -or $parameters.uniquename -cnotcontains 'OrderId' -or
    $parameters.uniquename -cnotcontains 'RequestId' -or $result.Count -ne 1 -or
    $result[0].uniquename -cne 'Reference' -or $result[0].type -ne 10 -or $result[0].statecode -ne 0) {
  throw 'Existing smp_SubmitReview has different inputs or outputs. Review it manually.'
}
foreach ($parameter in $parameters) {
  if ($parameter.type -ne 12 -or $parameter.isoptional -ne $false -or $parameter.statecode -ne 0) {
    throw 'Existing smp_SubmitReview must have two required, active GUID inputs.'
  }
}
$actionId = [guid]$action.customapiid
$members = @(Get-Rows ("solutioncomponents?`$select=objectid&`$filter=_solutionid_value eq $solutionId and objectid eq $actionId"))
if ($members.Count -ne 1 -or $members[0].objectid -ne $actionId) {
  throw 'Add the existing smp_SubmitReview to the specified solution before continuing.'
}
"Verified smp_SubmitReview in $Solution on $EnvironmentUrl. Check the PostOperation step separately."
