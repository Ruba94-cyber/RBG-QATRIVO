# Genera scenario_results.md dal file TRX di una esecuzione "Category=Chaos".
# Uso: dotnet test ... --no-build --filter "Category=Chaos" --logger "trx;LogFileName=chaos.trx" --results-directory <dir>
#      pwsh make_scenario_results.ps1 -Trx <dir>\chaos.trx -Out <...>\chaos_results\scenario_results.md
# Regola: PASS solo se almeno un test del gruppo e' stato ESEGUITO e tutti quelli eseguiti sono passati. Mai PASS per test non eseguiti.
param([Parameter(Mandatory)][string]$Trx, [Parameter(Mandatory)][string]$Out)
[xml]$x = Get-Content -LiteralPath $Trx -Raw
$ns = New-Object System.Xml.XmlNamespaceManager($x.NameTable); $ns.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
$rows = @()
foreach ($r in $x.SelectNodes('//t:UnitTestResult', $ns)) {
  $name = $r.testName
  if ($name -notmatch 'Chaos') { continue }
  $m = [regex]::Match($name, '\.(Chaos(?:Stress|Defect)?_?\d*[a-z]?)(?:_|\()')
  $key = if ($m.Success) { $m.Groups[1].Value } else { $name }
  $msg = ''
  $e = $r.SelectSingleNode('t:Output/t:ErrorInfo/t:Message', $ns); if ($e) { $msg = ($e.InnerText -split "`n")[0].Trim() }
  $rows += [pscustomobject]@{ Key = $key; Outcome = $r.outcome; Msg = $msg; Name = $name; Dur = $r.duration }
}
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('# Chaos suite - scenario results')
[void]$sb.AppendLine('')
[void]$sb.AppendLine('**All results below come from a SIMULATION on local disk (real repositories, real file system, real child processes, simulated clock and simulated OneDrive sync). It is NOT real OneDrive and does not prove OneDrive behaviour.**')
[void]$sb.AppendLine('')
[void]$sb.AppendLine("Source: ``$([IO.Path]::GetFileName($Trx))`` - generated $(Get-Date -Format s)")
[void]$sb.AppendLine('')
[void]$sb.AppendLine('| Scenario | Runs (seeds/phases) | Passed | Failed | Skipped | Result | Reason / first failure |')
[void]$sb.AppendLine('|---|---|---|---|---|---|---|')
$tot = @{PASS=0;FAIL=0;SKIPPED=0}
foreach ($g in ($rows | Group-Object Key | Sort-Object Name)) {
  $p = ($g.Group | ? Outcome -eq 'Passed').Count; $f = ($g.Group | ? Outcome -eq 'Failed').Count
  $s = ($g.Group | ? { $_.Outcome -eq 'NotExecuted' }).Count
  $res = if ($f -gt 0) { 'FAIL' } elseif ($p -gt 0) { 'PASS' } else { 'SKIPPED' }
  $tot[$res]++
  $reason = ''
  if ($f -gt 0) { $reason = ($g.Group | ? Outcome -eq 'Failed' | select -First 1).Msg }
  elseif ($res -eq 'SKIPPED') { $reason = ($g.Group | select -First 1).Msg }
  $reason = ($reason -replace '\|', '/') ; if ($reason.Length -gt 220) { $reason = $reason.Substring(0, 220) + '...' }
  [void]$sb.AppendLine("| $($g.Name) | $($g.Count) | $p | $f | $s | **$res** | $reason |")
}
[void]$sb.AppendLine('')
[void]$sb.AppendLine("Scenario groups: PASS=$($tot.PASS) FAIL=$($tot.FAIL) SKIPPED=$($tot.SKIPPED); individual test runs: $($rows.Count)")
New-Item -ItemType Directory -Force -Path (Split-Path $Out) | Out-Null
Set-Content -LiteralPath $Out -Value $sb.ToString() -Encoding UTF8
Write-Host "scritto $Out"
