function Set-TeamsAppRegistrationSingleTenant {
    param(
        [Parameter(Mandatory = $true)]
        [string]$AppServiceName,
        [Parameter(Mandatory = $true)]
        [string]$ResourceGroupName
    )
    $ErrorActionPreference = "Stop"
    $appService = Get-AzWebApp -ResourceGroupName  $ResourceGroupName -Name $AppServiceName
    if (($appService.SiteConfig.AppSettings | Where-Object { $_.Name -eq "AppSettings__IsFreeSaaS" -or $_.Name -eq "AppSettings:IsFreeSaaS" }).value -eq "true") {
        # The free SaaS deployment is multi-tenant by design
        return
    }
    $app = Get-AzADApplication -ObjectId ($appService.SiteConfig.AppSettings | Where-Object { $_.Name -eq "AppRegistrationTeamsAppId" }).value
    if ($null -eq $app) {
        throw "Could not find Teams App Registration"
        exit 1
    }

    if ($app.SignInAudience -ne "AzureADMyOrg") {
        Update-AzADApplication -ObjectId $app.Id -SignInAudience "AzureADMyOrg" -ErrorAction Stop
        Write-Host "The Teams app registration ($($app.AppId)) was changed to single tenant (accounts in this organizational directory only)." -ForegroundColor Cyan
    }
}
