# Doi namespace cho khop thu muc (UI va Machine) sau khi chuyen file.
#   - .cs  : dong "namespace" theo thu muc; thay "using <ns cu>;" bang cac namespace moi; them using cho cac
#            lop "anh em" truoc day cung namespace nay da tach sang thu muc khac; sua ten day du (UI.Views.X ...).
#   - .xaml: x:Class theo thu muc; xmlns:...="clr-namespace:<ns cu>" theo ns moi. Neu mot tien to (local:, views:...)
#            dung lop tu nhieu namespace moi thi tao them tien to (vd localFixture:) va doi cho dung.
# Chay o THU MUC GOC repo. Chay thu truoc:  powershell -ExecutionPolicy Bypass -File .\fix-namespaces.ps1 -DryRun
# Chay that:                              powershell -ExecutionPolicy Bypass -File .\fix-namespaces.ps1
param([switch]$DryRun)

$ErrorActionPreference = "Stop"
if (-not (Test-Path "UI\UI.csproj") -or -not (Test-Path "Machine\Machine.csproj")) {
    Write-Host "Sai thu muc: hay cd ve thu muc goc repo (co UI\ va Machine\)." -ForegroundColor Red
    return
}
$rootFull = (Get-Location).Path.TrimEnd('\')
$utf8Bom = New-Object System.Text.UTF8Encoding($true)

function Get-SrcFiles([string]$proj, [string]$ext) {
    Get-ChildItem $proj -Recurse -File -Filter "*$ext" | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Name.EndsWith($ext) }
}
function Get-NewNs([string]$path) {
    $dir = Split-Path $path -Parent
    return $dir.Substring($rootFull.Length).TrimStart('\').Replace('\', '.')
}

$nsRe    = [regex]'(?m)^(\s*)namespace\s+([\w.]+)'
$typeRe  = [regex]'(?m)^\s*(?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|file)\s+)*(?:class|record|struct|enum|interface)\s+(?:struct\s+|class\s+)?([A-Za-z_]\w*)'
$usingRe = [regex]'(?m)^[ \t]*using[ \t]+([\w.]+)[ \t]*;[ \t]*\r?\n'
$xmlnsRe = [regex]'xmlns:(\w+)="clr-namespace:([\w.]+)"'

# ---------- 1. Doc tat ca file .cs: namespace cu, namespace moi (theo thu muc), cac lop khai bao ----------
$script:info  = [ordered]@{}
$script:o2n   = @{}          # namespace cu -> tap namespace moi
$script:types = @{}          # ten lop -> namespace moi

$csFiles = @()
$csFiles += Get-SrcFiles "UI" ".cs"      | ForEach-Object { [pscustomobject]@{ Path = $_.FullName; Proj = "UI" } }
$csFiles += Get-SrcFiles "Machine" ".cs" | ForEach-Object { [pscustomobject]@{ Path = $_.FullName; Proj = "Machine" } }

foreach ($f in $csFiles) {
    $text = [IO.File]::ReadAllText($f.Path)
    $m = $nsRe.Match($text)
    if (-not $m.Success) { continue }
    $old = $m.Groups[2].Value
    $new = Get-NewNs $f.Path
    $script:info[$f.Path] = [pscustomobject]@{ Text = $text; Old = $old; New = $new; Proj = $f.Proj }
    if (-not $script:o2n.ContainsKey($old)) { $script:o2n[$old] = New-Object 'System.Collections.Generic.HashSet[string]' }
    [void]$script:o2n[$old].Add($new)
    foreach ($tm in $typeRe.Matches($text)) {
        $name = $tm.Groups[1].Value
        if (-not $script:types.ContainsKey($name)) { $script:types[$name] = $new }
    }
}

# Nhung file da doi namespace bang tay truoc do (Common, Converters...): ghi lai noi chung tung o
$seed = @{
    "UI.Services"   = @("UI.Common")
    "UI.ViewModels" = @("UI.Common")
    "UI.Views"      = @("UI.Converters")
    "UI.Runtime"    = @("UI.Common")
    "UI.Models"     = @("UI.Calibration")
}
foreach ($k in $seed.Keys) {
    if (-not $script:o2n.ContainsKey($k)) { $script:o2n[$k] = New-Object 'System.Collections.Generic.HashSet[string]' }
    foreach ($v in $seed[$k]) { [void]$script:o2n[$k].Add($v) }
}

# Namespace cu can doi = co it nhat mot namespace moi khac chinh no. Dai truoc, ngan sau.
$script:keys = @($script:o2n.Keys | Where-Object { -not ($script:o2n[$_].Count -eq 1 -and $script:o2n[$_].Contains($_)) } |
                 Sort-Object { $_.Length } -Descending)

Write-Host "Namespace cu -> moi:" -ForegroundColor Cyan
foreach ($k in $script:keys) { Write-Host ("  {0,-32} -> {1}" -f $k, (($script:o2n[$k] | Sort-Object) -join ", ")) }
Write-Host ""

# Ten day du "UI.Views.X" -> "<ns moi cua X>.X"
function Convert-FullNames([string]$text) {
    foreach ($k in $script:keys) {
        $pattern = '\b' + [regex]::Escape($k) + '\.([A-Za-z_]\w*)\b'
        $text = [regex]::Replace($text, $pattern, [System.Text.RegularExpressions.MatchEvaluator]{
            param($m)
            $ty = $m.Groups[1].Value
            if ($script:types.ContainsKey($ty)) { return $script:types[$ty] + "." + $ty }
            return $m.Value
        })
    }
    return $text
}
function Test-Visible([string]$ns, [string]$proj) { return ($proj -eq "UI") -or $ns.StartsWith("Machine.") }

# ---------- 2. Sua tung file .cs ----------
$changed = 0
foreach ($path in @($script:info.Keys)) {
    $e = $script:info[$path]
    $orig = $e.Text
    $nl = if ($orig.Contains("`r`n")) { "`r`n" } else { "`n" }

    # namespace
    $newNs = $e.New
    $t = $nsRe.Replace($orig, [System.Text.RegularExpressions.MatchEvaluator]{ param($m) $m.Groups[1].Value + "namespace " + $newNs }, 1)

    $pos  = $nsRe.Match($t).Index
    $head = $t.Substring(0, $pos)
    $body = $t.Substring($pos)

    # using <ns cu>; -> bo, ghi lai cac ns moi can them
    $script:want = New-Object 'System.Collections.Generic.List[string]'
    $head = $usingRe.Replace($head, [System.Text.RegularExpressions.MatchEvaluator]{
        param($m)
        $u = $m.Groups[1].Value
        if ($script:keys -contains $u) {
            foreach ($ns in ($script:o2n[$u] | Sort-Object)) { if (-not $script:want.Contains($ns)) { $script:want.Add($ns) } }
            return ""
        }
        return $m.Value
    })

    # lop anh em / namespace cha cu (truoc day thay nhau khong can using)
    $parts = $e.Old.Split('.')
    for ($i = $parts.Length; $i -gt 1; $i--) {
        $a = ($parts[0..($i - 1)]) -join '.'
        if ($script:keys -contains $a) {
            foreach ($ns in ($script:o2n[$a] | Sort-Object)) { if (-not $script:want.Contains($ns)) { $script:want.Add($ns) } }
        }
    }

    $existing = @($usingRe.Matches($head) | ForEach-Object { $_.Groups[1].Value })
    $add = @($script:want | Where-Object { $_ -ne $newNs -and (Test-Visible $_ $e.Proj) -and ($existing -notcontains $_) })
    if ($add.Count -gt 0) {
        $ins = ($add | ForEach-Object { "using $_;$nl" }) -join ""
        $ms = $usingRe.Matches($head)
        if ($ms.Count -gt 0) {
            $last = $ms[$ms.Count - 1]
            $at = $last.Index + $last.Length
            $head = $head.Substring(0, $at) + $ins + $head.Substring($at)
        } else {
            $head = $ins + $head
        }
    }

    $body = Convert-FullNames $body
    $t = $head + $body

    if ($t -ne $orig) {
        $changed++
        $rel = $path.Substring($rootFull.Length + 1)
        if ($e.Old -ne $newNs) { Write-Host ("  {0}: {1} -> {2}" -f $rel, $e.Old, $newNs) }
        else { Write-Host ("  {0}: sua using" -f $rel) }
        if (-not $DryRun) { [IO.File]::WriteAllText($path, $t, $utf8Bom) }
    }
}
Write-Host ""
Write-Host "File .cs thay doi: $changed" -ForegroundColor Green
Write-Host ""

# ---------- 3. Sua .xaml ----------
function Attr([string]$pf, [string]$n) {
    $asm = if ($n.StartsWith("Machine.")) { ";assembly=Machine" } else { "" }
    return "xmlns:$pf=`"clr-namespace:$n$asm`""
}
$xchanged = 0
$unknown = @()
foreach ($xf in Get-SrcFiles "UI" ".xaml") {
    $path = $xf.FullName
    $orig = [IO.File]::ReadAllText($path)
    $nl = if ($orig.Contains("`r`n")) { "`r`n" } else { "`n" }
    $t = Convert-FullNames $orig          # x:Class
    $own = Get-NewNs $path
    $rel = $path.Substring($rootFull.Length + 1)

    foreach ($m in @($xmlnsRe.Matches($t))) {
        $prefix = $m.Groups[1].Value
        $ns = $m.Groups[2].Value
        if ($script:keys -notcontains $ns) { continue }

        $used = @([regex]::Matches($t, '(?<![\w:])' + [regex]::Escape($prefix) + ':([A-Za-z_]\w*)') |
                  ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)

        $groups = [ordered]@{}
        foreach ($ty in $used) {
            $target = if ($script:types.ContainsKey($ty)) { $script:types[$ty] } else { $unknown += "$rel : ${prefix}:$ty"; $own }
            if (-not $groups.Contains($target)) { $groups[$target] = New-Object 'System.Collections.Generic.List[string]' }
            $groups[$target].Add($ty)
        }
        if ($groups.Count -eq 0) { $groups[$own] = New-Object 'System.Collections.Generic.List[string]' }

        $order = @($groups.Keys | Sort-Object { -$groups[$_].Count })

        # canh le theo cot cua thuoc tinh goc
        $idx = $t.IndexOf($m.Value)
        $lineStart = $t.LastIndexOf("`n", [Math]::Max(0, $idx - 1)) + 1
        $pad = $nl + (" " * ($idx - $lineStart))

        $attrs = @(Attr $prefix $order[0])
        for ($g = 1; $g -lt $order.Count; $g++) {
            $gns = $order[$g]
            $pf = $prefix + $gns.Split('.')[-1]
            $attrs += Attr $pf $gns
            foreach ($ty in $groups[$gns]) {
                $t = [regex]::Replace($t, '(?<![\w:])' + [regex]::Escape($prefix) + ':' + [regex]::Escape($ty) + '\b', "${pf}:$ty")
            }
        }
        $idx = $t.IndexOf($m.Value)
        $t = $t.Substring(0, $idx) + ($attrs -join $pad) + $t.Substring($idx + $m.Value.Length)
        Write-Host ("  {0}: {1}" -f $rel, ($attrs -join "  "))
    }

    if ($t -ne $orig) {
        $xchanged++
        if (-not $DryRun) { [IO.File]::WriteAllText($path, $t, $utf8Bom) }
    }
}
Write-Host ""
Write-Host "File .xaml thay doi: $xchanged" -ForegroundColor Green
if ($unknown.Count -gt 0) {
    Write-Host "Lop dung trong XAML ma khong tim thay khai bao (giu theo namespace cua file, kiem tra lai):" -ForegroundColor Yellow
    $unknown | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
}
if ($DryRun) { Write-Host ""; Write-Host "CHAY THU: chua ghi file nao. Bo -DryRun de ghi that." -ForegroundColor Cyan }
