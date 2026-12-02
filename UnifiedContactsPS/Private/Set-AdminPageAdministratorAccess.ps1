function Set-AdminPageAdministratorAccess {
    # Assigns the admin app role of the Admin Page app registration to a user and restricts sign-in to assigned principals.
    # The backend only accepts users holding this role on the admin endpoints.
    param(
        [Parameter(Mandatory = $true)]
        [string]$AppId,
        [Parameter(Mandatory = $true)]
        [string]$AppRoleId,
        [Parameter(Mandatory = $true)]
        [string]$PrincipalId
    )
    $ErrorActionPreference = "Stop"

    $servicePrincipal = Get-AzADServicePrincipal -ApplicationId $AppId -ErrorAction SilentlyContinue
    # Newly created app registrations may not be replicated in Microsoft Graph yet - hence the retries
    $tryCount = 0
    $lastError = $null
    while ($null -eq $servicePrincipal) {
        try {
            $servicePrincipal = New-AzADServicePrincipal -ApplicationId $AppId -ErrorAction Stop
        }
        catch {
            $lastError = $_
        }
        if ($null -eq $servicePrincipal) {
            $tryCount++
            if ($tryCount -ge 12) {
                throw "Could not create the service principal of the Admin Page app registration ($AppId). Error: $lastError"
            }
            Start-Sleep -Seconds 10
            $servicePrincipal = Get-AzADServicePrincipal -ApplicationId $AppId -ErrorAction SilentlyContinue
        }
    }

    # Assign the role first, so the administrator is not locked out once assignment is required.
    # The app role may not be replicated to the service principal yet - hence the retries.
    $assignmentPayload = @{
        principalId = $PrincipalId
        resourceId  = $servicePrincipal.Id
        appRoleId   = $AppRoleId
    } | ConvertTo-Json
    $tryCount = 0
    while ($true) {
        $response = Invoke-AzRestMethod -Method POST -Uri "https://graph.microsoft.com/v1.0/servicePrincipals/$($servicePrincipal.Id)/appRoleAssignedTo" -Payload $assignmentPayload
        if ($response.StatusCode -ge 200 -and $response.StatusCode -le 299) {
            break
        }
        if ($response.Content -match 'already exists') {
            break
        }
        $tryCount++
        if ($tryCount -ge 12) {
            throw "Could not assign the app role '$($Script:adminPageAdminRoleValue)' of the Admin Page app registration ($AppId) to principal $PrincipalId. Status: $($response.StatusCode) Response: $($response.Content)"
        }
        Start-Sleep -Seconds 10
    }

    # Only principals that are assigned to the Admin Page enterprise application can obtain tokens for it
    $tryCount = 0
    while ($true) {
        $response = Invoke-AzRestMethod -Method PATCH -Uri "https://graph.microsoft.com/v1.0/servicePrincipals/$($servicePrincipal.Id)" -Payload (@{ appRoleAssignmentRequired = $true } | ConvertTo-Json)
        if ($response.StatusCode -ge 200 -and $response.StatusCode -le 299) {
            break
        }
        $tryCount++
        if ($tryCount -ge 12) {
            throw "Could not restrict sign-in of the Admin Page enterprise application ($AppId) to assigned principals. Status: $($response.StatusCode) Response: $($response.Content)"
        }
        Start-Sleep -Seconds 10
    }
}
