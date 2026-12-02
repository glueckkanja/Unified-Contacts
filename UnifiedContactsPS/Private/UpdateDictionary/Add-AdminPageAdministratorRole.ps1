function Add-AdminPageAdministratorRole {
    param(
        [Parameter(Mandatory = $true)]
        [string]$AppServiceName,
        [Parameter(Mandatory = $true)]
        [string]$ResourceGroupName
    )
    $ErrorActionPreference = "Stop"
    $appService = Get-AzWebApp -ResourceGroupName  $ResourceGroupName -Name $AppServiceName
    $app = Get-AzADApplication -ObjectId ($appService.SiteConfig.AppSettings | Where-Object { $_.Name -eq "AppRegistrationAdminPageId" }).value
    if ($null -eq $app) {
        throw "Could not find Admin Page App Registration"
        exit 1
    }

    # The backend requires the app role AdminPage.Admin on every admin endpoint. Older installations do not have this role.
    $adminRole = $app.AppRole | Where-Object { $_.Value -eq $Script:adminPageAdminRoleValue } | Select-Object -First 1
    if ($null -eq $adminRole) {
        $adminRole = New-Object Microsoft.Azure.PowerShell.Cmdlets.Resources.MSGraph.Models.ApiV10.MicrosoftGraphAppRole
        $adminRole.AllowedMemberType = @("User")
        $adminRole.Description = "Allows to access and use the UnifiedContacts Admin page"
        $adminRole.DisplayName = $Script:adminPageAdminRoleValue
        $adminRole.Id = $Script:adminPageAdminRoleId
        $adminRole.IsEnabled = $true
        $adminRole.Value = $Script:adminPageAdminRoleValue

        # Keep all existing roles (e.g. Contacts.Database.ReadWrite.All)
        $appRoles = @()
        foreach ($existingRole in $app.AppRole) {
            if ($null -ne $existingRole) {
                $appRoles += $existingRole
            }
        }
        $appRoles += $adminRole
        Update-AzADApplication -ObjectId $app.Id -AppRole $appRoles -ErrorAction Stop | Out-Null
    }

    $me = Get-SignedInUser
    Set-AdminPageAdministratorAccess -AppId $app.AppId -AppRoleId $adminRole.Id -PrincipalId $me.Id

    Write-Host "The Unified Contacts Admin page is now restricted to users with the app role '$($Script:adminPageAdminRoleValue)'. The role was assigned to you ($($me.UserPrincipalName))." -ForegroundColor Cyan
    Write-Host "Assign further administrators in the Entra admin center: Enterprise applications > $($app.DisplayName) > Users and groups. All other accounts can no longer use the Admin page." -ForegroundColor Cyan
}
