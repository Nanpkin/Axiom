#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Position=0, ValueFromRemainingArguments)][string[]]$Path)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Push-Location $repo
try {
    if (!$Path) {
        $Path = @('AGENTS.md', 'README.md', 'ARCHITECTURE.md', 'src/README.md', 'tests/README.md', 'docs/README.md') +
            @(Get-ChildItem docs/development, docs/product, docs/architecture, docs/user -File -Filter '*.md' |
                ForEach-Object { [IO.Path]::GetRelativePath($repo, $_.FullName) })
    }
    $issues = [Collections.Generic.List[string]]::new()
    $links = 0
    foreach ($file in $Path) {
        $source = Get-Item -LiteralPath $file
        $inCode = $false
        $number = 0
        foreach ($line in Get-Content -LiteralPath $source.FullName -Encoding utf8) {
            $number++
            if ($line -match 'core-test-suites\.txt|powershell\.exe\b.*tools[/\\]|\b(?:dotnet|dotnet\.ps1)\s+test\s+(?:\.[/\\])?Axiom\.slnx\b') {
                $issues.Add("${file}:${number}  请核对旧的开发命令或测试清单")
            }
            if ($line -match '^\s*(?:```|~~~)') { $inCode = !$inCode; continue }
            if ($inCode) { continue }
            foreach ($link in [regex]::Matches($line, '\[[^\]]*\]\(([^)]+)\)')) {
                $href = $link.Groups[1].Value
                if ($href -match '^(?:[a-z]+:|//)') { continue }
                $links++
                $relative, $fragment = [Uri]::UnescapeDataString($href) -split '#', 2
                $target = if ($relative) { [IO.Path]::GetFullPath($relative, $source.DirectoryName) } else { $source.FullName }
                $local = [IO.Path]::GetRelativePath($repo, $target)
                if (![IO.Path]::IsPathRooted($local) -and $local -notmatch '^\.\.(?:[/\\]|$)' -and (Test-Path -LiteralPath $target)) {
                    if (!$fragment -or $target -notlike '*.md') { continue }
                    $headings = Get-Content -LiteralPath $target -Encoding utf8 | Where-Object { $_ -match '^#{1,6} ' } |
                        ForEach-Object { ($_ -replace '^#+\s+', '' -replace '[^\p{L}\p{N} _-]', '' -replace ' ', '-').ToLowerInvariant() }
                    if ($fragment -in $headings) { continue }
                }
                $issues.Add("${file}:${number}  找不到相对链接目标 $href")
            }
        }
    }
    if ($issues.Count) { $issues | Write-Output; throw "发现 $($issues.Count) 个文档问题。" }
    Write-Host "已检查 $($Path.Count) 份文档，$links 个相对链接。"
}
finally { Pop-Location }
