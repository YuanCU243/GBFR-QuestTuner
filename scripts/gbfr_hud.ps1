# GBFR Quest HUD - standalone overlay (multi-boss, outlined text)
# Reads %LOCALAPPDATA%\GBFRQuestSwitcher\hud.json (written by gbfr.dbg.questwatch)
# Placement: left edge, above the potion/item bar.
# Exits automatically when the game process is gone.
#
# 位置可用环境变量覆盖（像素，屏幕坐标）：
#   GBFR_HUD_X / GBFR_HUD_Y / GBFR_HUD_W / GBFR_HUD_FONT

# 最早写日志
$logPath = Join-Path $env:LOCALAPPDATA 'GBFRQuestSwitcher\hud_ps.log'
try {
    [System.IO.File]::AppendAllText($logPath, "[$(Get-Date -Format 'HH:mm:ss')] script start`r`n", [System.Text.Encoding]::UTF8)
} catch { }

# ---- 单实例锁：已经有一个 HUD 在跑就直接退出 ----
# 没有它的话，F2「预览 HUD」每点一次就多一个透明窗口，两个窗口文字叠在一起（重影）。
$script:hudMutexOk = $true
try {
    $script:hudMutex = New-Object System.Threading.Mutex($false, 'Local\GbfrQuestHudSingle')
    $script:hudMutexOk = $script:hudMutex.WaitOne(0)
} catch {
    $script:hudMutexOk = $true   # 互斥体异常（含上次崩溃遗留的"遗弃"状态）按可以启动处理
}
if (-not $script:hudMutexOk) {
    try { [System.IO.File]::AppendAllText($logPath, "[$(Get-Date -Format 'HH:mm:ss')] another HUD instance is running, exit`r`n", [System.Text.Encoding]::UTF8) } catch { }
    exit
}

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$ErrorActionPreference = 'SilentlyContinue'

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class HudWin32 {
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
"@

$WS_EX_TRANSPARENT = 0x00000020
$WS_EX_TOOLWINDOW  = 0x00000080
$GWL_EXSTYLE       = -20

$dataPath = Join-Path $env:LOCALAPPDATA 'GBFRQuestSwitcher\hud.json'

# ---- 位置 ----
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$sw = $screen.Width
$sh = $screen.Height
if ($sw -le 200) { $sw = 1707 }
if ($sh -le 200) { $sh = 1067 }

$boxW = 360
$baseX = [int]($sw * 0.008)
$baseY = [int]($sh * 0.56)
if ($env:GBFR_HUD_X) { $baseX = [int]$env:GBFR_HUD_X }
if ($env:GBFR_HUD_Y) { $baseY = [int]$env:GBFR_HUD_Y }
if ($env:GBFR_HUD_W) { $boxW = [int]$env:GBFR_HUD_W }
$fontSize = 11
if ($env:GBFR_HUD_FONT) { $fontSize = [int]$env:GBFR_HUD_FONT }

# ---- 读取 F2 修改器「血量显示」页保存的配置（覆盖上面的默认值）----
$cfgPath = Join-Path $env:LOCALAPPDATA 'GBFRQuestSwitcher\hud_config.json'
$cfgEnabled = $true
$cfgColor = '#FFFFFF'
$cfgOutline = '#242424'
$cfgOutlineWidth = 1
if (Test-Path $cfgPath) {
    try {
        $c = Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -ne $c.enabled) { $cfgEnabled = [bool]$c.enabled }
        if ($null -ne $c.x) { $baseX = [int]$c.x }
        if ($null -ne $c.y) { $baseY = [int]$c.y }
        if ($null -ne $c.font) { $fontSize = [int]$c.font }
        if ($c.color) { $cfgColor = [string]$c.color }
        if ($c.outline) { $cfgOutline = [string]$c.outline }
        if ($null -ne $c.outlineWidth) { $cfgOutlineWidth = [int]$c.outlineWidth }
    } catch { }
}
if (-not $cfgEnabled) {
    try { [System.IO.File]::AppendAllText($logPath, "[$(Get-Date -Format 'HH:mm:ss')] disabled by config, exit`r`n", [System.Text.Encoding]::UTF8) } catch { }
    exit
}
$lineH = [int]($fontSize + 7)
$singleH = $lineH + 6

try {
    [System.IO.File]::AppendAllText($logPath,
        "[$(Get-Date -Format 'HH:mm:ss')] screen=${sw}x${sh} -> x=$baseX y=$baseY w=$boxW font=$fontSize`r`n",
        [System.Text.Encoding]::UTF8)
} catch { }

$form = New-Object System.Windows.Forms.Form
$form.Text = 'GBFR Quest HUD'
$form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
$form.TopMost = $true
$form.ShowInTaskbar = $false
$form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
$form.Location = [System.Drawing.Point]::new($baseX, $baseY)
$form.Size = [System.Drawing.Size]::new($boxW, $singleH)
$form.BackColor = [System.Drawing.Color]::Black
$form.TransparencyKey = [System.Drawing.Color]::Black

# 字体与画笔（颜色来自配置）
$hudFont = New-Object System.Drawing.Font('Microsoft YaHei UI', $fontSize, [System.Drawing.FontStyle]::Bold)
try { $outlineColor = [System.Drawing.ColorTranslator]::FromHtml($cfgOutline) } catch { $outlineColor = [System.Drawing.Color]::FromArgb(36, 36, 36) }
try { $mainColor = [System.Drawing.ColorTranslator]::FromHtml($cfgColor) } catch { $mainColor = [System.Drawing.Color]::White }
# 描边用"近黑"而不是纯黑（纯黑会被 TransparencyKey 透明掉）
$outlineBrush = New-Object System.Drawing.SolidBrush $outlineColor
$whiteBrush   = New-Object System.Drawing.SolidBrush $mainColor
$goldBrush    = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 215, 0))
$redBrush     = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 90, 60))

$script:lines = @()          # 每项: @{ Text=..; Brush=.. }

$form.Add_Shown({
    $ex = [HudWin32]::GetWindowLong($form.Handle, $GWL_EXSTYLE)
    [void][HudWin32]::SetWindowLong($form.Handle, $GWL_EXSTYLE, ($ex -bor $WS_EX_TRANSPARENT -bor $WS_EX_TOOLWINDOW))
})

$form.Add_Paint({
    param($s, $e)
    $g = $e.Graphics
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $y = 3
    foreach ($ln in $script:lines) {
        if ([string]::IsNullOrEmpty($ln.Text)) { $y += $lineH; continue }
        # 按配置的粗细做描边（0=无描边）
        if ($cfgOutlineWidth -gt 0) {
            $ow = [Math]::Min(3, [Math]::Max(1, $cfgOutlineWidth))
            for ($dx = -$ow; $dx -le $ow; $dx++) {
                for ($dy = -$ow; $dy -le $ow; $dy++) {
                    if ($dx -eq 0 -and $dy -eq 0) { continue }
                    $g.DrawString($ln.Text, $hudFont, $outlineBrush, (2 + $dx), ($y + $dy))
                }
            }
        }
        # 正文
        $g.DrawString($ln.Text, $hudFont, $ln.Brush, 2, $y)
        $y += $lineH
    }
})

# 量文字实际像素宽度（用于自动撑开窗口，避免右侧截断）
function Measure-TextWidth([string]$s) {
    if ([string]::IsNullOrEmpty($s)) { return 0 }
    try {
        $g = $form.CreateGraphics()
        $sz = $g.MeasureString($s, $hudFont)
        $g.Dispose()
        return [int][Math]::Ceiling($sz.Width)
    } catch { return 0 }
}

function Set-Lines($arr) {
    $n = $arr.Count
    if ($n -gt 8) { $n = 8 }
    $script:lines = @($arr | Select-Object -First $n)
    if ($n -lt 1) {
        $script:lines = @()
        if ($form.Height -ne $singleH) {
            $form.Size = [System.Drawing.Size]::new($boxW, $singleH)
            $form.Location = [System.Drawing.Point]::new($baseX, $baseY)
        }
    } else {
        # 自动宽度：取最长一行的实测像素宽 + 左右边距，避免右侧截断
        $maxW = 0
        for ($k = 0; $k -lt $n; $k++) {
            $wv = Measure-TextWidth ([string]$arr[$k].Text)
            if ($wv -gt $maxW) { $maxW = $wv }
        }
        $wantW = [int]($maxW + 14)
        $scrW = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width
        if ($wantW -lt $boxW) { $wantW = $boxW }
        if ($wantW -gt ($scrW - $baseX - 4)) { $wantW = $scrW - $baseX - 4 }
        $h = $n * $lineH + 6
        if ($form.Height -ne $h -or $form.Width -ne $wantW) {
            # 底边固定，向上扩展
            $y = $baseY + $form.Height - $h
            $form.Size = [System.Drawing.Size]::new($wantW, $h)
            $form.Location = [System.Drawing.Point]::new($baseX, $y)
        }
    }
    $form.Invalidate()
}

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 120
$timer.Add_Tick({
    # 存活检测：僵尸进程（0 句柄 / 极小内存）不算「游戏还在」，否则退出不了
    $proc = Get-Process granblue_fantasy_relink -ErrorAction SilentlyContinue
    $alive = $false
    if ($proc) {
        foreach ($pr in @($proc)) {
            if ($pr.HandleCount -gt 0 -and $pr.WorkingSet64 -gt 20MB) { $alive = $true; break }
        }
    }
    if (-not $alive) { $timer.Stop(); $form.Close(); return }
    if (-not (Test-Path $dataPath)) { return }
    try {
        $txt = [System.IO.File]::ReadAllText($dataPath, [System.Text.Encoding]::UTF8)
        if ([string]::IsNullOrWhiteSpace($txt)) { return }
        $j = $txt | ConvertFrom-Json
        $items = @()
        if ($j.bosses -and $j.bosses.Count -gt 0) {
            $idx = 0
            foreach ($b in $j.bosses) {
                $m = 0
                [void][int64]::TryParse([string]$b.m, [ref]$m)
                if ($m -lt 1000000) { continue }
                $idx++
                $p = 0.0
                [void][double]::TryParse([string]$b.p, [ref]$p)
                $brush = $whiteBrush
                if ($p -le 25.0) { $brush = $redBrush }
                elseif ($p -le 50.0) { $brush = $goldBrush }
                $nm = ''
                if ($b.n) { $nm = ('{0}  ' -f [string]$b.n) }
                # 阶段信息：[当前阶段] 距下一阈值还差多少
                $phTxt = ''
                if ($b.ph) { $phTxt = ' [' + [string]$b.ph + ']' }
                # OD 状态：mode 0=Normal 1=Overdrive 2=Break
                $odTxt = ''
                $mo = -1
                [void][int]::TryParse([string]$b.mo, [ref]$mo)
                if ($mo -eq 1) { $odTxt = ' 「OD」' }
                elseif ($mo -eq 2) { $odTxt = ' 「BREAK」' }
                # 多血条 boss（世界）：第一条打空后进第二条，显示 [第N/M条]
                $barTxt = ''
                $barsN = 0
                [void][int]::TryParse([string]$b.bars, [ref]$barsN)
                if ($barsN -gt 1) {
                    $barN = 1
                    [void][int]::TryParse([string]$b.bar, [ref]$barN)
                    $barTxt = (' [第{0}/{1}条]' -f $barN, $barsN)
                }
                $nxTxt = ''
                if ($b.np) {
                    $tn = 0.0
                    [void][double]::TryParse([string]$b.tn, [ref]$tn)
                    if ($tn -gt 0) {
                        $nxTxt = ('  距{0}%（{1}）还差{2:0.0}%' -f [string]$b.nh, [string]$b.np, $tn)
                    } else {
                        $nxTxt = ('  →{0}%（{1}）' -f [string]$b.nh, [string]$b.np)
                    }
                }
                # OD 距离：odd = 还差多少 % 血量（按 boss 总血量算）；odm: 0=距 OD，1=距破防
                $odbarTxt = ''
                $odd = [double]::NaN
                if ($b.odd -ne $null) { [void][double]::TryParse([string]$b.odd, [ref]$odd) }
                if (-not [double]::IsNaN($odd)) {
                    if ($odd -le 0) {
                        $odbarTxt = '  已进入OD!'
                    } elseif ([int]$b.odm -eq 1) {
                        $odbarTxt = ('  距破防{0:0.0}%' -f $odd)
                    } else {
                        $odbarTxt = ('  距OD{0:0.0}%' -f $odd)
                    }
                }
                # 每个 boss 拆两行：第一行（编号/名字/血量/OD标记/阶段），第二行（距OD + 距下一阈值）
                $items += @{ Text = "#$idx  $nm$($b.cs) ($($b.p)%)$barTxt$odTxt$phTxt"; Brush = $brush }
                $line2 = ($odbarTxt + $nxTxt).Trim()
                if ($line2.Length -gt 0) {
                    $items += @{ Text = ('    ' + $line2); Brush = $brush }
                }
            }
        } elseif ([int64]$j.max -gt 0) {
            $p = 0.0
            [void][double]::TryParse([string]$j.pct, [ref]$p)
            $brush = $whiteBrush
            if ($p -le 25.0) { $brush = $redBrush }
            elseif ($p -le 50.0) { $brush = $goldBrush }
            $items += @{ Text = "$($j.curS) / $($j.maxS)  ($($j.pct)%)"; Brush = $brush }
        }
        Set-Lines $items
    } catch { }
})

$timer.Start()
[void]$form.ShowDialog()
$timer.Stop()
