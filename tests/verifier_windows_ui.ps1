param([Parameter(Mandatory)] [string] $Server, [Parameter(Mandatory)] [string] $Label)
$ErrorActionPreference = "Stop"
$Server = (Resolve-Path -LiteralPath $Server).Path
$before = (Get-Acl (Join-Path (Split-Path $Server) "apk-verifier")).Sddl
$fixture = Start-Process -WindowStyle Hidden -PassThru -FilePath (Get-Command python).Source -ArgumentList @(
  "tests/verifier_job.py", "--dotnet", ('"' + (Get-Command dotnet).Source + '"'), "--server", ('"' + $Server + '"'),
  "--packaged-verifier", "--fixture-cache", "fixtures", "--tools", "absent", "--android-jar", "absent",
  "--out", "$Label-fixture", "--serve")
try {
  for ($i = 0; $i -lt 90 -and !(Test-Path "$Label-fixture/ready.json"); ++$i) {
    if ($fixture.HasExited) { throw "Browser fixture stopped early" }
    Start-Sleep -Seconds 1
  }
  node tests/native_extension_repository_ui.cjs "$Label-fixture" "$Label-results"
  if ($LASTEXITCODE) { throw "Owner UI verification failed" }
} finally {
  if (Test-Path "$Label-fixture") { New-Item -ItemType File "$Label-fixture/stop" -Force | Out-Null }
  if (!$fixture.WaitForExit(15000)) { $fixture.Kill($true); throw "Fixture shutdown timed out" }
}
if ($fixture.ExitCode) { throw "Fixture exited with an error" }

if ($before -ne (Get-Acl (Join-Path (Split-Path $Server) "apk-verifier")).Sddl) { throw "Verifier payload ACL changed" }
if (Get-ChildItem $env:TEMP -Directory -Filter 'YomifoldVerifier-*') { throw "Verifier copy was retained" }
if (Get-ChildItem "$env:LOCALAPPDATA/Packages" -Directory -Filter 'Yomifold.Verify.*') { throw "Verifier profile was retained" }
Write-Host "Verified $Label owner UI and automatic isolation cleanup."
