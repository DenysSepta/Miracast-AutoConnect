$ErrorActionPreference = 'Stop'
$path = Join-Path $PSScriptRoot '../scripts/windows/miracast_connect.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$null)
$function = $ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Test-AuthenticatedTrigger'}, $true)
. ([scriptblock]::Create($function.Extent.Text))
$key = '000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f'
$first = 'MAC1|1800000000|000102030405060708090a0b0c0d0e0f|5b4bb6a2df28d89765276d11fd0f7f5193396b2f5614540dcd128813e119ae8c'
$second = 'MAC1|1800000001|100102030405060708090a0b0c0d0e0f|4b46b7e97242ecc9444927766c59048c2fa56f22070fc91c62079b0cfa8371bc'
$cache = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
function Assert-Trigger($name, $value, $expected, $time=1800000000, $secret=$key) {
    $ok = Test-AuthenticatedTrigger ([Text.Encoding]::ASCII.GetBytes($value)) $secret $time $cache
    if ($ok -ne $expected) { throw $name }
    Write-Output "PASS $name"
}
try {
    Assert-Trigger 'legacy' 'CONNECT_MIRACAST' $false
    Assert-Trigger 'legacy compatibility' 'MS-MICE_CONNECT_REQ:192.0.2.1:7250' $false
    Assert-Trigger 'unsigned' $first.Substring(0,48) $false
    Assert-Trigger 'wrong key' $first $false 1800000000 ('0'*64)
    Assert-Trigger 'missing key' $first $false 1800000000 ''
    Assert-Trigger 'tampered nonce' $first.Replace('000102','100102') $false
    Assert-Trigger 'tampered tag' $first.Replace('ae8c','ae8d') $false
    Assert-Trigger 'trailing newline' ($first + "`n") $false
    Assert-Trigger 'expired' $first $false 1800000061
    Assert-Trigger 'future' $first $false 1799999939
    Assert-Trigger 'Android vector' $first $true
    Assert-Trigger 'duplicate burst' $first $false
    Assert-Trigger 'new signed request' $second $true
    Assert-Trigger 'persistent replay cache' $first $false
} finally { [IO.File]::Delete($cache) }
