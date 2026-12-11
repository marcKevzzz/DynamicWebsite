param([string]$Instance = '(localdb)\MSSQLLocalDB')

$ErrorActionPreference = 'Stop'
$database = 'DcdVerify_Migration_' + [guid]::NewGuid().ToString('N')
$connection = "Server=$Instance;Database=$database;Integrated Security=true;TrustServerCertificate=true"
foreach ($target in @('20261118090000_RelationalPortfolio', '20261119110000_SignInHistory', '20261118090000_RelationalPortfolio', '20261119110000_SignInHistory', '20261119110000_SignInHistory')) {
    dotnet ef database update $target --no-build --connection $connection -- --environment Development
    if ($LASTEXITCODE) { throw "Migration to $target failed." }
}
Write-Output "Migration and repeat initialization passed on $database"
