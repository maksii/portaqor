#requires -Version 7.0
# Run in a separate pwsh process. The local function intercepts every Dataverse request.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$install = Join-Path $PSScriptRoot 'Install-SubmitReview.ps1'
$options = @{
  EnvironmentUrl = 'https://yourorg.crm4.dynamics.com/'
  Solution = 'ReviewSample'
  ExecutePrivilegeName = 'prvReadsmp_order'
  AccessToken = [securestring]::new()
}
$mock = @{
  Writes = 0
  Members = $true
  SolutionRow = @{
    solutionid = [guid]::NewGuid().ToString()
    uniquename = $options.Solution
    ismanaged = $false
    publisherid = @{ customizationprefix = 'smp' }
  }
  Privilege = $options.ExecutePrivilegeName
  Actions = @()
}

function Invoke-RestMethod($Method, $Uri, $Authentication, $Token, $MaximumRedirection, $Headers, $ContentType, $Body) {
  $base = $options.EnvironmentUrl + 'api/data/v9.2/'
  if (!$Uri.StartsWith($base) -or $Authentication -ne 'Bearer' -or
      $Token -ne $options.AccessToken -or $MaximumRedirection -ne 0) { throw 'Unexpected transport.' }
  $path = $Uri.Substring($base.Length)
  if ($Method -eq 'Post') {
    $mock.Writes++
    if ($path -ne 'customapis' -or $ContentType -ne 'application/json' -or
        $Headers['MSCRM.SolutionUniqueName'] -cne $options.Solution) { throw 'Wrong solution or endpoint.' }
    $row = $Body | ConvertFrom-Json
    foreach ($component in @($row) + $row.CustomAPIRequestParameters + $row.CustomAPIResponseProperties) {
      if (!$component.PSObject.Properties['description'] -or [string]::IsNullOrWhiteSpace($component.description)) {
        throw 'Dataverse requires a description for each custom API component.'
      }
    }
    $row | Add-Member -NotePropertyMembers @{ customapiid = [guid]::NewGuid().ToString(); ismanaged = $false; statecode = 0 }
    foreach ($child in $row.CustomAPIRequestParameters + $row.CustomAPIResponseProperties) {
      $child | Add-Member -NotePropertyName statecode -NotePropertyValue 0
    }
    $mock.Actions = @($row)
    return
  }
  if ($Method -ne 'Get') { throw 'Unexpected method.' }
  switch ($path.Split('?')[0]) {
    'solutions' { return @{ value = @($mock.SolutionRow) } }
    'privileges' { return @{ value = @(@{ name = $mock.Privilege }) } }
    'customapis' {
      if ($mock.ContainsKey('Paged')) { return [pscustomobject]@{ value = @(); '@odata.nextLink' = 'more' } }
      return [pscustomobject]@{ value = $mock.Actions }
    }
    'solutioncomponents' {
      $id = $mock.Actions[0].customapiid
      if (!$path.Contains($id) -or !$path.Contains($mock.SolutionRow.solutionid)) { throw 'Missing component filter.' }
      if (!$mock.Members) { return @{ value = @() } }
      return @{ value = @(@{ objectid = $id }) }
    }
    default { throw 'Unexpected read.' }
  }
}

function Assert-Refused([string] $Expected) {
  $before = $mock.Writes
  try {
    $null = & $install @options -Apply
    throw 'Unexpected success.'
  } catch {
    if (!$_.Exception.Message.Contains($Expected)) { throw }
  }
  if ($mock.Writes -ne $before) { throw 'Unexpected write.' }
}

if ((& $install @options) -notlike 'Would create*' -or $mock.Writes -ne 0) { throw 'Preview failed.' }
$mock.SolutionRow.ismanaged = $true
Assert-Refused 'unmanaged solution'
$mock.SolutionRow.ismanaged = $false
$mock.Privilege = ''
Assert-Refused 'existing Dataverse privilege'
$mock.Privilege = $options.ExecutePrivilegeName
$mock.Paged = $true
Assert-Refused 'incomplete result'
$mock.Remove('Paged')

foreach ($run in 1, 2) {
  if ((& $install @options -Apply) -notlike 'Verified*' -or $mock.Writes -ne 1) { throw "Install $run failed." }
}
$action = $mock.Actions[0]
if ($action.PSObject.Properties['PluginTypeId'] -or $action.PSObject.Properties['PluginTypeId@odata.bind'] -or
    $action.allowedcustomprocessingsteptype -ne 2 -or
    $action.bindingtype -ne 0 -or $action.executeprivilegename -cne $options.ExecutePrivilegeName -or
    $action.CustomAPIRequestParameters[0].type -ne 12 -or $action.CustomAPIResponseProperties[0].type -ne 10) {
  throw 'Incorrect custom API payload.'
}
$mock.Members = $false
Assert-Refused 'specified solution'
$mock.Members = $true
$action | Add-Member -NotePropertyName _plugintypeid_value -NotePropertyValue ([guid]::NewGuid())
Assert-Refused 'action settings'
$action._plugintypeid_value = $null
$action.executeprivilegename = ''
Assert-Refused 'action settings'
$action.executeprivilegename = $options.ExecutePrivilegeName
$action.CustomAPIRequestParameters[0].isoptional = $true
Assert-Refused 'required, active GUID'
$action.CustomAPIRequestParameters[0].isoptional = $false
$action.CustomAPIResponseProperties[0].uniquename = 'reference'
Assert-Refused 'inputs or outputs'
'SubmitReview setup tests passed.'
