param([switch]$Hidden)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$logPath = Join-Path $PSScriptRoot 'switcher.log'
function Write-Log([string]$m) {
    try { Add-Content -Path $logPath -Value ("[" + (Get-Date -Format 'HH:mm:ss') + "] " + $m) -Encoding UTF8 } catch { }
}

Write-Log '=== switcher start ==='

$mutex = New-Object System.Threading.Mutex($false, 'Local\GBFRQuestSwitcher')
if (-not $mutex.WaitOne(0)) {
    Write-Log 'another instance already running, activating it'
    try {
        Add-Type @"
using System;
using System.Runtime.InteropServices;
public class SwitcherWin32 {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string n);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
}
"@
        $h = [SwitcherWin32]::FindWindow($null, '碧蓝幻想 Relink - 强度修改器')
        if ($h -ne [IntPtr]::Zero) {
            [SwitcherWin32]::ShowWindow($h, 5) | Out-Null
            [SwitcherWin32]::SetForegroundWindow($h) | Out-Null
            Write-Log 'existing window activated'
        }
    } catch { Write-Log "activate failed: $($_.Exception.Message)" }
    exit 0
}
Write-Log 'single instance acquired'

$ErrorActionPreference = 'Stop'

try {
    $configDir = Join-Path $env:LOCALAPPDATA 'GBFRQuestSwitcher'
    $configPath = Join-Path $configDir 'Config.json'
    $runtimeConfigPath = Join-Path $configDir 'RuntimeConfig.json'
    $hudConfigPath = Join-Path $configDir 'hud_config.json'
    New-Item -ItemType Directory -Force -Path $configDir | Out-Null

    # ── 界面语言：zh / en / jp（存在 RuntimeConfig.json 的 Language 字段）──
    $uiLang = 'zh'
    try {
        if (Test-Path $runtimeConfigPath) {
            $lj = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($lj.Language) { $uiLang = [string]$lj.Language }
        }
    } catch { }
    if ($uiLang -notin @('zh', 'en', 'jp')) { $uiLang = 'zh' }

    # 语言表（界面文本）
    $L = @{
        zh = @{
            tabQuest = '随机任务修改'; tabOverride = '任务覆盖'; tabTotal = '任务总倍率修改'
            tabZero = 'Zero 任务设置'; tabDiag = '检测'; tabOpt = '选项'; tabHud = '血量显示'
            listFile = '任务清单_简体.txt'
            search = '搜索：'; applyBtn = '应用选中任务'; restoreBtn = '还原（取消任务替换）'
            overrideChk = '普通任务也替换（选任意已解锁任务当入口）'
            lvOn = '启用「等级同步」Mod'; lvOff = '还原（禁用「等级同步」Mod）'
            ovAdd = '添加选中任务（双击列表也行）'; ovSave = '保存任务覆盖（进任务时生效）'; ovReset = '还原默认配置'
            totSave = '保存总倍率（进任务时生效）'; totReset = '恢复默认倍率'
            zeroSave = '保存 Zero 任务设置'; diagSave = '保存检测设置'; optSave = '保存总开关'
            hudSave = '保存血量显示设置'; hudPreview = '预览 HUD'
            chkMaster = '启用本模组全部功能（总开关）'
            chkForceHost = '强制房主模式（房主转让后血量不生效时勾选）'
            chkNoLink = '联机时不广播血量（测试用）'
            chkCapture = '网络抓包调试'
            chkHud = '启用血量显示 HUD（游戏画面上的透明覆盖层）'
            chkSummon = '启用「无尽召唤石」掉落（改数据表，重启游戏后生效）'
            lblFont = '字号'; lblX = 'X 位置'; lblY = 'Y 位置'; lblColor = '文字颜色'; lblOutline = '描边粗细'
            colId = '任务ID'; colName = '任务名称'; colDiff = '难度'; colHp = '血量'; colDmg = '伤害'
            colStun = '昏厥%'; colStunCd = '昏冷'; colOd = '黄条变化'; colCd = '出招CD'; colDrop = '掉落'; colDel = '删'
            diffEasy = '新手/普通'; diffHard = '老手'; diffZakka = '泽卡英雄'; diffChaos = '浪迹天涯'; diffEndless = '无尽'
        }
        en = @{
            tabQuest = 'Random Quest'; tabOverride = 'Quest Override'; tabTotal = 'Difficulty Multipliers'
            tabZero = 'Zero Settings'; tabDiag = 'Diagnostics'; tabOpt = 'Options'; tabHud = 'HP Display'
            listFile = '任务清单_英文.txt'
            search = 'Search:'; applyBtn = 'Apply Selected Quest'; restoreBtn = 'Revert (cancel replacement)'
            overrideChk = 'Replace normal quests too'
            lvOn = 'Enable Level Sync Mod'; lvOff = 'Revert (disable Level Sync)'
            ovAdd = 'Add Selected Quest (or double-click)'; ovSave = 'Save Quest Override'; ovReset = 'Reset to Default'
            totSave = 'Save Multipliers'; totReset = 'Reset Multipliers'
            zeroSave = 'Save Zero Settings'; diagSave = 'Save Diagnostics'; optSave = 'Save Master Switch'
            hudSave = 'Save HUD Settings'; hudPreview = 'Preview HUD'
            chkMaster = 'Enable all features (master switch)'
            chkForceHost = 'Force host mode'
            chkNoLink = 'No HP broadcast in co-op (debug)'
            chkCapture = 'Network packet capture (debug)'
            chkHud = 'Enable HP HUD overlay'
            chkSummon = 'Endless summon drops (table mod, needs restart)'
            lblFont = 'Font'; lblX = 'X Pos'; lblY = 'Y Pos'; lblColor = 'Text color'; lblOutline = 'Outline'
            colId = 'Quest ID'; colName = 'Name'; colDiff = 'Diff'; colHp = 'HP'; colDmg = 'Damage'
            colStun = 'Stun%'; colStunCd = 'StunCD'; colOd = 'OD Rate'; colCd = 'Atk CD'; colDrop = 'Drops'; colDel = 'Del'
            diffEasy = 'Easy/Normal'; diffHard = 'Hard'; diffZakka = 'Zakka Hero'; diffChaos = 'Roaming'; diffEndless = 'Endless'
        }
        jp = @{
            tabQuest = 'ランダムクエスト'; tabOverride = 'クエスト上書き'; tabTotal = '難易度倍率'
            tabZero = 'Zero 設定'; tabDiag = '診断'; tabOpt = 'オプション'; tabHud = 'HP 表示'
            listFile = '任务清单_日文.txt'
            search = '検索:'; applyBtn = '選択クエストを適用'; restoreBtn = '復元（置換を解除）'
            overrideChk = '通常クエストも置換'
            lvOn = 'レベル同期Modを有効化'; lvOff = '復元（レベル同期を無効化）'
            ovAdd = '選択クエストを追加（ダブルクリック可）'; ovSave = '上書きを保存'; ovReset = 'デフォルトに戻す'
            totSave = '倍率を保存'; totReset = 'デフォルト倍率に戻す'
            zeroSave = 'Zero設定を保存'; diagSave = '診断設定を保存'; optSave = 'マスタースイッチを保存'
            hudSave = 'HUD設定を保存'; hudPreview = 'HUDをプレビュー'
            chkMaster = '全機能を有効化（マスタースイッチ）'
            chkForceHost = '強制ホストモード'
            chkNoLink = '協力プレイ時にHPを送信しない（デバッグ）'
            chkCapture = 'パケットキャプチャ（デバッグ）'
            chkHud = 'HP表示HUDを有効化'
            chkSummon = 'エンドレス召喚石ドロップ（テーブル変更・再起動必要）'
            lblFont = 'フォント'; lblX = 'X 位置'; lblY = 'Y 位置'; lblColor = '文字色'; lblOutline = '縁取り'
            colId = 'クエストID'; colName = '名前'; colDiff = '難易度'; colHp = 'HP'; colDmg = 'ダメージ'
            colStun = 'スタン%'; colStunCd = 'スタンCD'; colOd = 'OD率'; colCd = '攻撃CD'; colDrop = 'ドロップ'; colDel = '削除'
            diffEasy = 'イージー/ノーマル'; diffHard = 'ハード'; diffZakka = 'ザッカ英雄'; diffChaos = '流浪'; diffEndless = 'エンドレス'
        }
    }
    $T = $L[$uiLang]
    if (-not $T) { $T = $L['zh'] }

    $listPath = Join-Path $PSScriptRoot $T['listFile']
    # 清单不存在时回退到简体
    if (-not (Test-Path $listPath)) { $listPath = Join-Path $PSScriptRoot '任务清单_简体.txt' }
    Write-Log "lang=$uiLang list=$(Split-Path $listPath -Leaf)"
    Write-Log "list exists=$(Test-Path $listPath)"

    if (-not (Test-Path $listPath)) { exit 1 }

    $allQuests = @()
    foreach ($line in [IO.File]::ReadAllLines($listPath, [Text.Encoding]::UTF8)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $parts = $line -split "`t", 2
        if ($parts.Count -eq 2) {
            $allQuests += [pscustomobject]@{ Id = $parts[0].Trim(); Name = $parts[1].Trim() }
        }
    }
    Write-Log "quests: $($allQuests.Count)"

    function Load-RuntimeConfig {
        $defaults = @{ MonsterHp = 1.0; OdRate = 1.0; BreakDamage = 1.0; Defense = 1.0; Stun = 100.0; StunCooldown = 1.0; StunCdEasy = 1.0; StunCdHard = 1.0; StunCdZakka = 1.0; StunCdChaos = 1.0; StunCdZero = 1.0; StunCdEndless = 1.0; MonsterDamage = 1.0; OverdriveState = 0; CapturePackets = $false }
        if (Test-Path $runtimeConfigPath) {
            try {
                $j = Get-Content $runtimeConfigPath -Raw | ConvertFrom-Json
                if ($null -ne $j.MonsterHp) { $defaults.MonsterHp = [double]$j.MonsterHp }
                if ($null -ne $j.OdRate) { $defaults.OdRate = [double]$j.OdRate }
                if ($null -ne $j.BreakDamage) { $defaults.BreakDamage = [double]$j.BreakDamage }
                if ($null -ne $j.Defense) { $defaults.Defense = [double]$j.Defense }
                if ($null -ne $j.Stun) { $defaults.Stun = [double]$j.Stun }
                if ($null -ne $j.MonsterDamage) { $defaults.MonsterDamage = [double]$j.MonsterDamage }
                if ($null -ne $j.OverdriveState) { $defaults.OverdriveState = [int]$j.OverdriveState }
                if ($null -ne $j.CapturePackets) { $defaults.CapturePackets = [bool]$j.CapturePackets }
            } catch { }
        }
        return $defaults
    }
    function Save-RuntimeConfig($cfg) {
        $json = $cfg | ConvertTo-Json -Depth 3
        [IO.File]::WriteAllText($runtimeConfigPath, $json, (New-Object Text.UTF8Encoding($false)))
    }
    $rt = Load-RuntimeConfig

    $form = New-Object System.Windows.Forms.Form
    $form.Text = '碧蓝幻想 Relink - 强度修改器'
    $form.Size = New-Object System.Drawing.Size(720, 880)
    $form.StartPosition = 'CenterScreen'
    $form.TopMost = $true

    $tabs = New-Object System.Windows.Forms.TabControl
    $tabs.Location = New-Object System.Drawing.Point(6, 6)
    $tabs.Size = New-Object System.Drawing.Size(695, 830)
    $form.Controls.Add($tabs)



    # ── 任务覆盖页 v7：DataGridView 表格 ──
    $tabOverride = New-Object System.Windows.Forms.TabPage
    $tabOverride.Text = $T['tabOverride']
    $tabs.TabPages.Add($tabOverride)
    $overrideFile = Join-Path $configDir '任务覆盖.json'
    $ovList = New-Object System.Collections.Generic.List[object]
    if (Test-Path $overrideFile) {
        try {
            $rawOv = Get-Content $overrideFile -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($it in $rawOv) { if ($null -ne $it) { [void]$ovList.Add($it) } }
        } catch { }
    }

    $modDirPath = Split-Path $PSScriptRoot
    $difMap = @{}
    $difPath = Join-Path $modDirPath '任务难度表.json'
    if (Test-Path $difPath) { try { foreach ($d in (Get-Content $difPath -Raw | ConvertFrom-Json)) { if ($d.Id) { $difMap[[string]$d.Id] = [string]$d.DIF } } } catch { } }
    function Get-DifLabel([string]$qid, [string]$difText) {
        $seg = $qid.Substring(0, 3)
        if ($seg -eq '401' -or $seg -eq '402' -or $seg -eq '403') { return $T['diffEasy'] }
        if ($seg -eq '404' -or $seg -eq '405' -or $seg -eq '406') { return $T['diffHard'] }
        if ($seg -eq '407') { return $T['diffZakka'] }
        if ($seg -eq '408' -or $seg -eq '409' -or $seg -eq '40A') { return $T['diffChaos'] }
        if ($seg -eq '40B') { return $T['diffEndless'] }
        if ($difText -match 'DIF_(\d+)') { $n = [int]$matches[1] } else { return '' }
        if ($n -le 60) { return $T['diffEasy'] }
        if ($n -le 115) { return $T['diffHard'] }
        if ($n -le 330) { return $T['diffZakka'] }
        return $T['diffChaos']
    }

    $ovGrid = New-Object System.Windows.Forms.DataGridView
    $ovGrid.Location = New-Object System.Drawing.Point(8, 26)
    $ovGrid.Size = New-Object System.Drawing.Size(654, 430)
    $ovGrid.AllowUserToAddRows = $false
    $ovGrid.AllowUserToDeleteRows = $false
    $ovGrid.RowHeadersVisible = $false
    $ovGrid.SelectionMode = 'FullRowSelect'
    $ovGrid.MultiSelect = $false
    $ovGrid.AutoSizeColumnsMode = 'None'
    $ovGrid.ColumnHeadersHeightSizeMode = 'AutoSize'
    $ovGrid.Font = New-Object System.Drawing.Font('Microsoft YaHei', 8)
    $ovGrid.RowTemplate.Height = 26
    # 列顺序：0任务ID 1名称 2难度 3血量 4伤害 5昏厥% 6昏冷 7黄条变化 8出招CD 9删
    # 【出招CD】= BOSS 出招冷却倍率（1=原版，0.5=冷却走两倍速、出招更勤），由 mod 在任务内实时扣减 BOSS AI 冷却剩余时间
    foreach ($cdef in @(@($T['colId'], 62), @($T['colName'], 112), @($T['colDiff'], 52), @($T['colHp'], 44), @($T['colDmg'], 44), @($T['colStun'], 46), @($T['colStunCd'], 40), @($T['colOd'], 56), @($T['colCd'], 52))) {
        $col = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
        $col.HeaderText = $cdef[0]
        $col.Width = $cdef[1]
        $col.SortMode = 'NotSortable'
        [void]$ovGrid.Columns.Add($col)
    }
    # 第 9 列：删
    $colDel = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
    $colDel.HeaderText = $T['colDel']
    $colDel.Width = 32
    $colDel.SortMode = 'NotSortable'
    [void]$ovGrid.Columns.Add($colDel)
    $tabOverride.Controls.Add($ovGrid)

    for ($i = 0; $i -lt 30; $i++) {
        $rowIdx = $ovGrid.Rows.Add()
        $row = $ovGrid.Rows[$rowIdx]
        $row.Cells[0].Value = ''
        $row.Cells[1].Value = ''
        $row.Cells[2].Value = ''
        $row.Cells[3].Value = ''
        $row.Cells[4].Value = ''
        $row.Cells[5].Value = '100'
        $row.Cells[6].Value = '1'
        $row.Cells[7].Value = '1'
        $row.Cells[8].Value = '1'
        $row.Cells[9].Value = 'X'
    }

    $script:ovGridFill = {
        param($rowIdx, $qid)
        $row = $ovGrid.Rows[$rowIdx]
        if ($qid -eq '') { $row.Cells[0].Value=''; $row.Cells[1].Value=''; $row.Cells[2].Value=''; $row.Cells[3].Value=''; $row.Cells[4].Value=''; $row.Cells[5].Value=''; $row.Cells[6].Value=''; $row.Cells[7].Value=''; $row.Cells[8].Value=''; return }
        $nm = ''
        foreach ($q in $allQuests) { if ($q.Id -eq $qid) { $nm = $q.Name; break } }
        $df = ''
        if ($difMap.ContainsKey([string]$qid)) { $df = Get-DifLabel $qid $difMap[[string]$qid] }
        $row.Cells[0].Value = $qid
        $row.Cells[1].Value = $nm
        $row.Cells[2].Value = $df
        if ("$($row.Cells[3].Value)" -eq '') { $row.Cells[3].Value = '1' }
        if ("$($row.Cells[4].Value)" -eq '') { $row.Cells[4].Value = '1' }
        if ("$($row.Cells[5].Value)" -eq '') { $row.Cells[5].Value = '100' }
        if ("$($row.Cells[6].Value)" -eq '') { $row.Cells[6].Value = '1' }
        if ("$($row.Cells[7].Value)" -eq '') { $row.Cells[7].Value = '1' }
        if ("$($row.Cells[8].Value)" -eq '') { $row.Cells[8].Value = '1' }
    }

    $script:ovAddById = {
        param($qid)
        if ($qid -eq '') { return }
        for ($i = 0; $i -lt 30; $i++) {
            if ("$($ovGrid.Rows[$i].Cells[0].Value)" -eq '') { & $script:ovGridFill $i $qid; return }
        }
        & $script:ovGridFill 0 $qid
    }

    # 默认行（7 项）：任务ID, 血量, 伤害, 昏厥%, 昏冷, 黄条变化, 出招CD
    $ovDefaults = @(        @('407312', 40, 10, 25, 4, 0.5, 1),
        @('407324', 25, 2, 70, 4, 0.5, 1),
        @('407325', 10, 2, 70, 4, 0.5, 1),
        @('407323', 25, 2, 20, 4, 0.5, 1),
        @('40A303', 2.5, 2, 90, 1, 1, 1),
        @('40A312', 2.5, 2, 90, 1, 1, 1),
        @('40A322', 1, 1.5, 100, 1, 1, 1),
        @('40A324', 2.5, 2, 90, 1, 1, 1),
        @('40A325', 2.5, 2, 90, 1, 1, 1),
        @('40A326', 1, 1.5, 100, 1, 1, 1),
        @('40A328', 2.5, 2, 90, 1, 1, 1),
        @('40A329', 2.5, 2, 90, 1, 1, 1),
        @('40A330', 2.5, 1.5, 90, 1, 1, 1),
        @('408310', 2.5, 2, 90, 1, 1, 1),
        @('409315', 1, 1, 90, 2, 1, 1),
        @('407301', 1, 1, 25, 5, 1, 1)
    )
    $ovSearch = New-Object System.Windows.Forms.TextBox
    $ovSearch.Location = New-Object System.Drawing.Point(8, 464)
    $ovSearch.Size = New-Object System.Drawing.Size(654, 24)
    $tabOverride.Controls.Add($ovSearch)
    $ovListBox = New-Object System.Windows.Forms.ListBox
    $ovListBox.Location = New-Object System.Drawing.Point(8, 490)
    $ovListBox.Size = New-Object System.Drawing.Size(654, 120)
    $tabOverride.Controls.Add($ovListBox)
    $ovUpdateList = {
        $ovListBox.Items.Clear()
        $f2 = $ovSearch.Text.Trim()
        $count = 0
        foreach ($q in $allQuests) {
            if ($f2 -eq '' -or $q.Name.Contains($f2) -or $q.Id.Contains($f2.ToUpper())) {
                $df = ''
                if ($difMap.ContainsKey([string]$q.Id)) { $df = Get-DifLabel $q.Id $difMap[[string]$q.Id] }
                [void]$ovListBox.Items.Add(($q.Id + '  ' + $q.Name + '  [' + $df + ']'))
                $count++
                if ($count -ge 500) { break }
            }
        }
    }
    $ovSearch.Add_TextChanged($ovUpdateList)
    $ovAddBtn = New-Object System.Windows.Forms.Button
    $ovAddBtn.Text = $T['ovAdd']
    $ovAddBtn.Location = New-Object System.Drawing.Point(8, 618)
    $ovAddBtn.Size = New-Object System.Drawing.Size(200, 32)
    $tabOverride.Controls.Add($ovAddBtn)
    $ovAddBtnFn = {
        try {
            if ($ovListBox.SelectedIndex -lt 0) { return }
            $line = [string]$ovListBox.Items[$ovListBox.SelectedIndex]
            & $script:ovAddById (($line.Trim() -split '\s+')[0])
        } catch { }
    }
    $ovAddBtn.Add_Click($ovAddBtnFn)
    $ovListBox.Add_DoubleClick($ovAddBtnFn)
    $ovGrid.Add_CellContentClick({
        param($s2, $e2)
        if ($e2.ColumnIndex -eq 9) {
            $r = $ovGrid.Rows[$e2.RowIndex]
            $r.Cells[0].Value=''; $r.Cells[1].Value=''; $r.Cells[2].Value=''; $r.Cells[3].Value=''; $r.Cells[4].Value=''; $r.Cells[5].Value=''; $r.Cells[6].Value=''; $r.Cells[7].Value=''; $r.Cells[8].Value=''; $r.Cells[9].Value=''
        }
    })
    $ovSave = New-Object System.Windows.Forms.Button
    $ovSave.Text = $T['ovSave']
    $ovSave.Location = New-Object System.Drawing.Point(420, 618)
    $ovSave.Size = New-Object System.Drawing.Size(242, 32)
    $ovSave.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9, [System.Drawing.FontStyle]::Bold)
    $tabOverride.Controls.Add($ovSave)
    $ovResetButton = New-Object System.Windows.Forms.Button
    $ovResetButton.Text = $T['ovReset']
    $ovResetButton.Location = New-Object System.Drawing.Point(214, 618)
    $ovResetButton.Size = New-Object System.Drawing.Size(200, 32)
    $ovResetButton.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $tabOverride.Controls.Add($ovResetButton)
    $ovResetFn = {
        for ($i = 0; $i -lt 30; $i++) {
            $r = $ovGrid.Rows[$i]
            $r.Cells[0].Value=''; $r.Cells[1].Value=''; $r.Cells[2].Value=''; $r.Cells[3].Value=''; $r.Cells[4].Value=''; $r.Cells[5].Value=''; $r.Cells[6].Value=''; $r.Cells[7].Value=''; $r.Cells[8].Value=''
        }
        for ($i = 0; $i -lt $ovDefaults.Count; $i++) {
            & $script:ovGridFill $i ([string]$ovDefaults[$i][0])
            $ovGrid.Rows[$i].Cells[3].Value = [string]$ovDefaults[$i][1]
            $ovGrid.Rows[$i].Cells[4].Value = [string]$ovDefaults[$i][2]
            $ovGrid.Rows[$i].Cells[5].Value = [string]$ovDefaults[$i][3]
            $ovGrid.Rows[$i].Cells[6].Value = [string]$ovDefaults[$i][4]
            $ovGrid.Rows[$i].Cells[7].Value = [string]$ovDefaults[$i][5]
            $ovGrid.Rows[$i].Cells[8].Value = [string]$ovDefaults[$i][6]
        }
        $ovStatus.Text = '已恢复默认配置（记得点保存）'
    }
    $ovResetButton.Add_Click($ovResetFn)
    $ovStatus = New-Object System.Windows.Forms.Label
    $ovStatus.Location = New-Object System.Drawing.Point(8, 656)
    $ovStatus.Size = New-Object System.Drawing.Size(654, 20)
    $ovStatus.ForeColor = [System.Drawing.Color]::DarkGreen
    $tabOverride.Controls.Add($ovStatus)
    $ovSaveFn = {
        try {
            $list = @()
            for ($k = 0; $k -lt 30; $k++) {
                $id = "$($ovGrid.Rows[$k].Cells[0].Value)".Trim()
                if ($id -eq '') { continue }
                # 逐列解析：3血量 4伤害 5昏厥% 6昏冷 7黄条变化 8出招CD
                $hp = 1.0; $dm = 1.0; $st = 1.0; $sc = 1.0; $od = 1.0; $bc = 1.0
                [void][double]::TryParse("$($ovGrid.Rows[$k].Cells[3].Value)".Trim(), [ref]$hp)
                [void][double]::TryParse("$($ovGrid.Rows[$k].Cells[4].Value)".Trim(), [ref]$dm)
                [void][double]::TryParse("$($ovGrid.Rows[$k].Cells[5].Value)".Trim(), [ref]$st)
                [void][double]::TryParse("$($ovGrid.Rows[$k].Cells[6].Value)".Trim(), [ref]$sc)
                [void][double]::TryParse("$($ovGrid.Rows[$k].Cells[7].Value)".Trim(), [ref]$od)
                [void][double]::TryParse("$($ovGrid.Rows[$k].Cells[8].Value)".Trim(), [ref]$bc)

                if ($hp -le 0) { $hp = 1.0 }
                if ($dm -le 0) { $dm = 1.0 }
                if ($st -le 0) { $st = 1.0 }
                if ($sc -lt 0) { $sc = 0.0 } elseif ($sc -gt 5) { $sc = 5.0 }
                if ($od -lt 0.1) { $od = 1.0 } elseif ($od -gt 20) { $od = 20.0 }
                if ($bc -le 0) { $bc = 1.0 } elseif ($bc -lt 0.05) { $bc = 0.05 } elseif ($bc -gt 5) { $bc = 5.0 }

                $list += [pscustomobject]@{ Id = $id; Health = $hp; Damage = $dm; Stun = $st; StunCooldown = $sc; OdRate = $od; BossCool = $bc }
            }
            [IO.File]::WriteAllText($overrideFile, (ConvertTo-Json -InputObject @($list) -Depth 3), (New-Object Text.UTF8Encoding($false)))
            $ovStatus.Text = ('已保存 ' + $list.Count + ' 条（进任务时生效）')
        } catch { $ovStatus.Text = ('保存失败：' + $_.Exception.Message) }
    }
    $ovSave.Add_Click($ovSaveFn)
    $ovHint2 = New-Object System.Windows.Forms.Label
    $ovHint2.Text = '用法：搜索任务 → 双击结果（或点「添加选中任务」）填入第一个空行 → 设血量/伤害/昏厥积累%/昏冷/黄条变化 → 保存 → 进任务生效。' + [Environment]::NewLine + '单位：倍率（1=原版，20000=2 万倍，0.6=60%）。' + [Environment]::NewLine + '【昏厥积累%】100=原版，10=只剩 10%（扎斯巴那档），越小越难昏厥；401~403 段不应用（防加载卡）。' + [Environment]::NewLine + '【昏冷】昏厥冷却时长倍率（1=原版，0=无冷却，4=冷却四倍长）。' + [Environment]::NewLine + '【黄条变化】黄条（OD 条）增减速度倍率：1=原版，2=快一倍（更快进 OD），0.5=慢一半。' + [Environment]::NewLine + '【出招CD】BOSS 出招冷却倍率：1=原版，0.5=冷却走两倍速（10 秒变 5 秒，出招更勤），0.2≈几乎不歇；>1 会让 BOSS 更懒（变慢）。范围 0.05~5。仅任务内生效，退出任务自动停手。' + [Environment]::NewLine + '【血量参考】单机可到几十亿；联机高血量可能卡结算（建议按需降低）。最终超过 1 万亿自动截断。点「X」清除该行。'
    $ovHint2.Location = New-Object System.Drawing.Point(8, 682)
    $ovHint2.Size = New-Object System.Drawing.Size(654, 130)
    $ovHint2.Font = New-Object System.Drawing.Font('Microsoft YaHei', 8)
    $ovHint2.ForeColor = [System.Drawing.Color]::DimGray
    $tabOverride.Controls.Add($ovHint2)
    for ($i = 0; $i -lt [Math]::Min(30, $ovList.Count); $i++) {
        if ($null -ne $ovList[$i]) {
            & $script:ovGridFill $i ([string]$ovList[$i].Id)
            $ovGrid.Rows[$i].Cells[3].Value = [string]$ovList[$i].Health
            $ovGrid.Rows[$i].Cells[4].Value = [string]$ovList[$i].Damage
            $ovStunVal = 1
            if ($null -ne $ovList[$i].Stun) { $ovStunVal = $ovList[$i].Stun }
            $ovGrid.Rows[$i].Cells[5].Value = [string]$ovStunVal
            $ovScVal = 1
            if ($null -ne $ovList[$i].StunCooldown) { $ovScVal = $ovList[$i].StunCooldown }
            $ovGrid.Rows[$i].Cells[6].Value = [string]$ovScVal
            $ovOdVal = 1
            if ($null -ne $ovList[$i].OdRate) { $ovOdVal = $ovList[$i].OdRate }
            $ovGrid.Rows[$i].Cells[7].Value = [string]$ovOdVal
            $ovBcVal = 1
            if ($null -ne $ovList[$i].BossCool) { $ovBcVal = $ovList[$i].BossCool }
            $ovGrid.Rows[$i].Cells[8].Value = [string]$ovBcVal

        }
    }
    & $ovUpdateList    # ── 任务总倍率修改页 ──
    $tabTotal = New-Object System.Windows.Forms.TabPage
    $tabTotal.Text = $T['tabTotal']
    $tabs.TabPages.Add($tabTotal)
    $totRt = @{}
    if (Test-Path $runtimeConfigPath) { try { $jj = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json; foreach ($p in $jj.PSObject.Properties) { $totRt[$p.Name] = $p.Value } } catch { } }
    $totDefs = @(
        @{K='HealthEasy'; L='新手/普通'; D='20000'},
        @{K='HealthHard'; L='老手'; D='500'},
        @{K='HealthZakka'; L='泽卡英雄'; D='40'},
        @{K='HealthChaos'; L='浪迹天涯'; D='1.5'},
        @{K='HealthEndless'; L='无尽'; D='1'},
        @{K='DamageEasy'; L='新手/普通'; D='150'},
        @{K='DamageHard'; L='老手'; D='35'},
        @{K='DamageZakka'; L='泽卡英雄'; D='4'},
        @{K='DamageChaos'; L='浪迹天涯'; D='1.05'},
        @{K='DamageEndless'; L='无尽'; D='1'},
        @{K='StunEasy'; L='新手/普通'; D='100'},
        @{K='StunHard'; L='老手'; D='15'},
        @{K='StunZakka'; L='泽卡英雄'; D='25'},
        @{K='StunChaos'; L='浪迹天涯'; D='90'},
        @{K='StunEndless'; L='无尽'; D='100'},
        @{K='StunCdEasy'; L='新手/普通'; D='4'},
        @{K='StunCdHard'; L='老手'; D='4'},
        @{K='StunCdZakka'; L='泽卡英雄'; D='4'},
        @{K='StunCdChaos'; L='浪迹天涯'; D='1'},
        @{K='StunCdEndless'; L='无尽'; D='1'},
        @{K='OdRateEasy'; L='新手/普通'; D='0.5'},
        @{K='OdRateHard'; L='老手'; D='0.5'},
        @{K='OdRateZakka'; L='泽卡英雄'; D='0.5'},
        @{K='OdRateChaos'; L='浪迹天涯'; D='1'},
        @{K='OdRateEndless'; L='无尽'; D='1'},
        # 出招冷却：BOSS 出招冷却倍率（1=原版；0.5=冷却走两倍速、出招更勤；>1 变懒），0.05~5
        @{K='BossCoolEasy'; L='新手/普通'; D='1'},
        @{K='BossCoolHard'; L='老手'; D='1'},
        @{K='BossCoolZakka'; L='泽卡英雄'; D='1'},
        @{K='BossCoolChaos'; L='浪迹天涯'; D='1'},
        @{K='BossCoolEndless'; L='无尽'; D='1'}
    )
    $script:totDefs = $totDefs
    $script:totBoxes = @{}
    $thy = 28
    # 6 列 × 6 档：血量 / 伤害 / 昏厥积累% / 昏厥冷却 / 黄条变化 / 出招冷却
    # 布局：col = floor(i/6)，row = i % 6；每列宽 110（tabs 宽 695）
    $totHeads = @('血量倍率', '伤害倍率', '昏厥积累%', '昏厥冷却', '黄条变化', '出招冷却')
    for ($c = 0; $c -lt 6; $c++) {
        $hb = New-Object System.Windows.Forms.Label
        $hb.Text = $totHeads[$c]
        $hb.Location = New-Object System.Drawing.Point((8 + $c * 110), 6)
        $hb.Size = New-Object System.Drawing.Size(104, 20)
        $hb.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9, [System.Drawing.FontStyle]::Bold)
        $tabTotal.Controls.Add($hb)
    }
    for ($i = 0; $i -lt $totDefs.Count; $i++) {
        $col = [int][Math]::Floor($i / 5)
        $row = $i % 5
        $lx = 8 + $col * 110
        $yy = $thy + $row * 32
        $lb = New-Object System.Windows.Forms.Label
        $lb.Text = $totDefs[$i].L
        $lb.Location = New-Object System.Drawing.Point($lx, ($yy + 3))
        $lb.Size = New-Object System.Drawing.Size(62, 20)
        $lb.Font = New-Object System.Drawing.Font('Microsoft YaHei', 8)
        $tabTotal.Controls.Add($lb)
        $tb = New-Object System.Windows.Forms.TextBox
        $tb.Location = New-Object System.Drawing.Point(($lx + 62), $yy)
        $tb.Size = New-Object System.Drawing.Size(46, 24)
        $cur = $totDefs[$i].D
        if ($totRt.ContainsKey($totDefs[$i].K)) { $cur = [string]$totRt[$totDefs[$i].K] }
        $tb.Text = $cur
        $tabTotal.Controls.Add($tb)
        $script:totBoxes[$totDefs[$i].K] = $tb
    }
    $totSave = New-Object System.Windows.Forms.Button
    $totSave.Text = $T['totSave']
    $totSave.Location = New-Object System.Drawing.Point(8, 210)
    $totSave.Size = New-Object System.Drawing.Size(430, 36)
    $totSave.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabTotal.Controls.Add($totSave)
    $totReset = New-Object System.Windows.Forms.Button
    $totReset.Text = $T['totReset']
    $totReset.Location = New-Object System.Drawing.Point(448, 210)
    $totReset.Size = New-Object System.Drawing.Size(150, 36)
    $totReset.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $tabTotal.Controls.Add($totReset)
    $totResetFn = {
        foreach ($d in $script:totDefs) { if ($script:totBoxes.ContainsKey($d.K)) { $script:totBoxes[$d.K].Text = $d.D } }
        $totStatus.Text = '已恢复默认值（记得点保存）'
    }
    $totReset.Add_Click($totResetFn)
    $totStatus = New-Object System.Windows.Forms.Label
    $totStatus.Location = New-Object System.Drawing.Point(8, 254)
    $totStatus.Size = New-Object System.Drawing.Size(600, 20)
    $totStatus.ForeColor = [System.Drawing.Color]::DarkGreen
    $tabTotal.Controls.Add($totStatus)
    $totNote = New-Object System.Windows.Forms.Label
    $totNote.Text = '用法：按难度设置「怪物血量倍率」「怪物伤害倍率」「昏厥积累%」「昏厥冷却」「黄条变化」，保存后进任务时生效（mod 每次轮询读取）。' + [Environment]::NewLine + '单位：倍率（1=原版，20000=2 万倍，0.6=60%）。' + [Environment]::NewLine + '【昏厥积累%】100 = 原版；10 = 基础昏厥积累只剩 10%（扎斯巴那档）；越小越难打昏厥，范围 1~100。实现方式：10A 代码注入（每次攻击的昏厥积累量 × 设定百分比），本地计算、不依赖网络同步，联机延迟时也稳定。注意：昏厥积累已改为本地代码注入，不再给 boss 挂状态，所有难度都生效、不会卡加载。' + [Environment]::NewLine + '分档依据：按游戏内难度页的任务段 —— 401~403 新手/普通，404~406 老手，407 泽卡英雄，408/409/40A 浪迹天涯，40B 无尽。' + [Environment]::NewLine + 'Zero 任务（0x407321）单独走 Zero 倍率；单任务覆盖优先于这里的通用倍率。' + [Environment]::NewLine + '【血量参考】游戏本身支持几十亿血量（单人结算正常）；但联机高血量可能卡结算，联机时建议适度降低。最终血量超过 1 万亿会被自动截断（防极端溢出）。' + [Environment]::NewLine + '【黄条变化】黄条增减速度倍率：1=原版，2=快一倍（更快进 OD），0.5=慢一半。走代码注入（实时），单任务覆盖优先于难度档。' + [Environment]::NewLine + '【出招冷却】BOSS 出招冷却倍率：1=原版；0.5=冷却走两倍速（10 秒变 5 秒，出招更勤）；0.2≈几乎不歇；>1 让 BOSS 更懒。实现：进任务后每 100ms 按比例扣减 BOSS AI 冷却组件的剩余时间（不改指令、不改数据文件），退出任务即停手、不需要还原。单任务覆盖优先于难度档。'
    $totNote.Location = New-Object System.Drawing.Point(8, 280)
    $totNote.Size = New-Object System.Drawing.Size(660, 270)
    $totNote.Font = New-Object System.Drawing.Font('Microsoft YaHei', 8)
    $totNote.ForeColor = [System.Drawing.Color]::DimGray
    $tabTotal.Controls.Add($totNote)

    # ── Zero 任务设置页：路西法本体（横排行）+ 试炼物件 ──
    $tabZero = New-Object System.Windows.Forms.TabPage
    $tabZero.Text = $T['tabZero']
    $tabs.TabPages.Add($tabZero)
    $script:zeroBoxes = @{}
    $zrt = @{}
    if (Test-Path $runtimeConfigPath) { try { $zj = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json; foreach ($zp in $zj.PSObject.Properties) { $zrt[$zp.Name] = $zp.Value } } catch { } }
    $zy = 16

    $bossHdr = New-Object System.Windows.Forms.Label
    $bossHdr.Text = '路西法本体（0x407321，优先于总倍率、低于单任务覆盖）'
    $bossHdr.Location = New-Object System.Drawing.Point(16, $zy)
    $bossHdr.Size = New-Object System.Drawing.Size(600, 22)
    $bossHdr.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabZero.Controls.Add($bossHdr)
    $zy += 28

    $bossDefs = @(
        @{K='HealthZero';  L='血量倍率';   D='14'},
        @{K='DamageZero';  L='伤害倍率';   D='1.5'},
        @{K='StunZero';    L='昏厥积累%';  D='95'},
        @{K='StunCdZero';  L='昏厥冷却';   D='1'},
        @{K='OdRateZero';  L='黄条变化';   D='1'},
        @{K='BossCoolZero';L='出招冷却';   D='1'}
    )
    foreach ($bd in $bossDefs) {
        $bl = New-Object System.Windows.Forms.Label
        $bl.Text = $bd.L
        $bl.Location = New-Object System.Drawing.Point(16, $zy)
        $bl.Size = New-Object System.Drawing.Size(120, 22)
        $bl.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
        $tabZero.Controls.Add($bl)
        $bt = New-Object System.Windows.Forms.TextBox
        $bt.Location = New-Object System.Drawing.Point(140, ($zy - 2))
        $bt.Size = New-Object System.Drawing.Size(110, 24)
        $cur2 = $bd.D
        if ($zrt.ContainsKey($bd.K) -and $null -ne $zrt[$bd.K]) { $cur2 = [string]$zrt[$bd.K] }
        $bt.Text = $cur2
        $tabZero.Controls.Add($bt)
        $script:zeroBoxes[$bd.K] = $bt
        $zy += 32
    }

    $zy += 14
    $orbHdr = New-Object System.Windows.Forms.Label
    $orbHdr.Text = '试炼物件（单位：万；走「写初始化参数让游戏自己设血」）'
    $orbHdr.Location = New-Object System.Drawing.Point(16, $zy)
    $orbHdr.Size = New-Object System.Drawing.Size(600, 22)
    $orbHdr.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabZero.Controls.Add($orbHdr)
    $zy += 28

    $zeroDefs = @(
        @{K='ZeroOrbHpW';     L='试炼球血量（万）'; D='200'},
        @{K='ZeroSwordAW';    L='试炼三剑 A（万）'; D='7000'},
        @{K='ZeroSwordBW';    L='试炼三剑 B（万）'; D='11000'},
        @{K='ZeroSwordCW';    L='试炼三剑 C（万）'; D='9000'},
        @{K='ZeroEndSwordAW'; L='终焉三剑 A（万）'; D='24500'},
        @{K='ZeroEndSwordBW'; L='终焉三剑 B（万）'; D='38500'},
        @{K='ZeroEndSwordCW'; L='终焉三剑 C（万）'; D='31500'}
    )
    foreach ($zd in $zeroDefs) {
        $zl = New-Object System.Windows.Forms.Label
        $zl.Text = $zd.L
        $zl.Location = New-Object System.Drawing.Point(16, $zy)
        $zl.Size = New-Object System.Drawing.Size(160, 22)
        $zl.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
        $tabZero.Controls.Add($zl)
        $zt = New-Object System.Windows.Forms.TextBox
        $zt.Location = New-Object System.Drawing.Point(180, ($zy - 2))
        $zt.Size = New-Object System.Drawing.Size(110, 24)
        $cur = $zd.D
        if ($zrt.ContainsKey($zd.K) -and $null -ne $zrt[$zd.K]) { $cur = [string]$zrt[$zd.K] }
        $zt.Text = $cur
        $tabZero.Controls.Add($zt)
        $script:zeroBoxes[$zd.K] = $zt
        $zy += 32
    }

    $zy += 8

    $zeroSave = New-Object System.Windows.Forms.Button
    $zeroSave.Text = $T['zeroSave']
    $zeroSave.Location = New-Object System.Drawing.Point(16, $zy)
    $zeroSave.Size = New-Object System.Drawing.Size(240, 36)
    $zeroSave.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabZero.Controls.Add($zeroSave)
    $zy += 44

    $zeroStatus = New-Object System.Windows.Forms.Label
    $zeroStatus.Location = New-Object System.Drawing.Point(16, $zy)
    $zeroStatus.Size = New-Object System.Drawing.Size(600, 22)
    $zeroStatus.ForeColor = [System.Drawing.Color]::DarkGreen
    $tabZero.Controls.Add($zeroStatus)
    $zy += 28

    $zeroNote = New-Object System.Windows.Forms.Label
    $zeroNote.Text = '这一页只影响 Zero 任务（0x407321）：上半是路西法本体（走任务倍率逻辑），下半是试炼球/三剑（走初始化参数，游戏自己设血）。' + [Environment]::NewLine + '改完点保存，进任务生效。路西法本体血量仍可被「任务覆盖」里的同任务条目覆盖（单任务覆盖优先）。'
    $zeroNote.Location = New-Object System.Drawing.Point(16, $zy)
    $zeroNote.Size = New-Object System.Drawing.Size(650, 80)
    $zeroNote.Font = New-Object System.Drawing.Font('Microsoft YaHei', 8)
    $zeroNote.ForeColor = [System.Drawing.Color]::DimGray
    $tabZero.Controls.Add($zeroNote)

    $zeroSaveFn = {
        try {
            $j = @{}
            if (Test-Path $runtimeConfigPath) { try { $old = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json; foreach ($p in $old.PSObject.Properties) { $j[$p.Name] = $p.Value } } catch { } }
            foreach ($k in $script:zeroBoxes.Keys) {
                $v = 0.0
                [void][double]::TryParse($script:zeroBoxes[$k].Text.Trim(), [ref]$v)
                if ($v -le 0) { $v = 1.0 }
                if ($v -gt 1000000) { $v = 1000000.0 }
                $j[$k] = $v
            }
            [IO.File]::WriteAllText($runtimeConfigPath, (ConvertTo-Json -InputObject $j -Depth 3), (New-Object Text.UTF8Encoding($false)))
            $zeroStatus.Text = '已保存（进任务时生效）'
        } catch { $zeroStatus.Text = ('保存失败：' + $_.Exception.Message) }
    }
    $zeroSave.Add_Click($zeroSaveFn)
    $totSaveFn = {
        try {
            $j = @{}
            if (Test-Path $runtimeConfigPath) { try { $old = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json; foreach ($p in $old.PSObject.Properties) { $j[$p.Name] = $p.Value } } catch { } }
            foreach ($k in $script:totBoxes.Keys) {
                $v = 1.0
                [void][double]::TryParse($script:totBoxes[$k].Text.Trim(), [ref]$v)
                if ($v -le 0) { $v = 1.0 }
                $j[$k] = $v
            }
            [IO.File]::WriteAllText($runtimeConfigPath, (ConvertTo-Json -InputObject $j -Depth 3), (New-Object Text.UTF8Encoding($false)))
            $totStatus.Text = '已保存（进任务时生效）'
        } catch { $totStatus.Text = ('保存失败：' + $_.Exception.Message) }
    }
    $totSave.Add_Click($totSaveFn)

    # ── 检测页：抓包与诊断开关 ──
    $tabDiag = New-Object System.Windows.Forms.TabPage
    $tabDiag.Text = $T['tabDiag']
    $tabs.TabPages.Add($tabDiag)
    $chkCapture = New-Object System.Windows.Forms.CheckBox
    $chkCapture.Text = $T['chkCapture']
    $chkCapture.Location = New-Object System.Drawing.Point(16, 16)
    $chkCapture.Size = New-Object System.Drawing.Size(650, 24)
    $chkCapture.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $chkCapture.Checked = [bool]$rt.CapturePackets
    $tabDiag.Controls.Add($chkCapture)
    $diagDefs = @(
        @{ K='DiagWrapSend'; T='WRAP_SEND 收发包诊断（联机时每个包都经过，卡联机嫌疑最大）' },
        @{ K='DiagChgMatch'; T='CHG_MATCH 匹配参数诊断（每次匹配会打大量 DUMP 日志）' },
        @{ K='DiagSetMatchMode'; T='SET_MATCH_MODE 匹配模式诊断' },
        @{ K='DiagLobby'; T='LOBBY_ACTION 大厅动作诊断（会打 DUMP 日志）' },
        @{ K='DiagVeh'; T='VEH 硬件断点 watchpoint（任务槽写入监控）' }
    )
    $diagBoxes = @{}
    $dy = 44
    foreach ($d in $diagDefs) {
        $cb = New-Object System.Windows.Forms.CheckBox
        $cb.Text = $d.T
        $cb.Location = New-Object System.Drawing.Point(16, $dy)
        $cb.Size = New-Object System.Drawing.Size(650, 24)
        $cb.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
        $cb.Checked = [bool]$rt.($d.K)
        $tabDiag.Controls.Add($cb)
        $diagBoxes[$d.K] = $cb
        $dy += 28
    }
    $diagNote = New-Object System.Windows.Forms.Label
    $diagNote.Text = '【诊断钩子】默认全关。联机卡在「正在连接」时，把下面开关逐个打开（每次只开一个）就能定位是哪个卡联机；平时保持全关。' + [Environment]::NewLine + '· WRAP_SEND：收发包热路径，嫌疑最大（抓包也需要它开着）' + [Environment]::NewLine + '· CHG_MATCH / LOBBY_ACTION：会打大量 DUMP 日志，联机匹配/加载时可能拖慢' + [Environment]::NewLine + '· SET_MATCH_MODE / VEH：低频/调试用' + [Environment]::NewLine + [Environment]::NewLine + '数据类日志（CFG_SNAPSHOT、HP_*、STUN_*、TASK_*）始终写入 questwatch.log，不用开关。'
    $diagNote.Location = New-Object System.Drawing.Point(16, ($dy + 4))
    $diagNote.Size = New-Object System.Drawing.Size(650, 110)
    $diagNote.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $diagNote.ForeColor = [System.Drawing.Color]::DimGray
    $tabDiag.Controls.Add($diagNote)
    $diagSave = New-Object System.Windows.Forms.Button
    $diagSave.Text = $T['diagSave']
    $diagSave.Location = New-Object System.Drawing.Point(16, ($dy + 122))
    $diagSave.Size = New-Object System.Drawing.Size(160, 32)
    $diagSave.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabDiag.Controls.Add($diagSave)
    $diagStatus = New-Object System.Windows.Forms.Label
    $diagStatus.Location = New-Object System.Drawing.Point(16, ($dy + 162))
    $diagStatus.Size = New-Object System.Drawing.Size(650, 22)
    $diagStatus.ForeColor = [System.Drawing.Color]::DarkGreen
    $tabDiag.Controls.Add($diagStatus)
    $diagSaveFn = {
        try {
            $j = @{}
            if (Test-Path $runtimeConfigPath) {
                try { $old = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json; foreach ($p in $old.PSObject.Properties) { $j[$p.Name] = $p.Value } } catch { }
            }
            $j['CapturePackets'] = [bool]$chkCapture.Checked
            foreach ($k in @('DiagWrapSend','DiagChgMatch','DiagSetMatchMode','DiagLobby','DiagVeh')) {
                $j[$k] = [bool]$diagBoxes[$k].Checked
            }
            [IO.File]::WriteAllText($runtimeConfigPath, (ConvertTo-Json -InputObject $j -Depth 3), (New-Object Text.UTF8Encoding($false)))
            $diagStatus.Text = '已保存（约 5 秒内生效；诊断钩子开关建议重启游戏更彻底）'
        } catch { $diagStatus.Text = ('保存失败：' + $_.Exception.Message) }
    }
    $diagSave.Add_Click($diagSaveFn)

    # ── 选项页：模组总开关 ──
    $tabOpt = New-Object System.Windows.Forms.TabPage
    $tabOpt.Text = $T['tabOpt']
    $tabs.TabPages.Add($tabOpt)
    $chkMaster = New-Object System.Windows.Forms.CheckBox
    $chkMaster.Text = $T['chkMaster']
    $chkMaster.Location = New-Object System.Drawing.Point(16, 18)
    $chkMaster.Size = New-Object System.Drawing.Size(620, 28)
    $chkMaster.Font = New-Object System.Drawing.Font('Microsoft YaHei', 11, [System.Drawing.FontStyle]::Bold)
    $chkMaster.Checked = $true
    try {
        if (Test-Path $runtimeConfigPath) {
            $mj = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $mj.MasterEnable) { $chkMaster.Checked = [bool]$mj.MasterEnable }
        }
    } catch { }
    $tabOpt.Controls.Add($chkMaster)
    $chkForceHost = New-Object System.Windows.Forms.CheckBox
    $chkForceHost.Text = $T['chkForceHost']
    $chkForceHost.Location = New-Object System.Drawing.Point(16, 50)
    $chkForceHost.Size = New-Object System.Drawing.Size(620, 24)
    $chkForceHost.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $chkForceHost.Checked = [bool]$rt.ForceHost
    $tabOpt.Controls.Add($chkForceHost)
    $chkNoLinkBroadcast = New-Object System.Windows.Forms.CheckBox
    $chkNoLinkBroadcast.Text = $T['chkNoLink']
    $chkNoLinkBroadcast.Location = New-Object System.Drawing.Point(16, 76)
    $chkNoLinkBroadcast.Size = New-Object System.Drawing.Size(620, 24)
    $chkNoLinkBroadcast.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $chkNoLinkBroadcast.Checked = [bool]$rt.NoLinkBroadcast
    $tabOpt.Controls.Add($chkNoLinkBroadcast)
    $chkSummon = New-Object System.Windows.Forms.CheckBox
    $chkSummon.Text = $T['chkSummon']
    $chkSummon.Location = New-Object System.Drawing.Point(16, 104)
    $chkSummon.Size = New-Object System.Drawing.Size(650, 24)
    $chkSummon.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $chkSummon.ForeColor = [System.Drawing.Color]::DarkBlue
    $chkSummon.Checked = (Test-Path (Join-Path $modDirPath 'GBFR\data\system\table\reward_summon.tbl'))
    $tabOpt.Controls.Add($chkSummon)
    $optNote = New-Object System.Windows.Forms.Label
    $optNote.Text = '【总开关】关闭后本模组所有功能停止生效，并主动还原已应用的修改：' + [Environment]::NewLine + '· 怪物血量：已缩放的怪物按当前血量比例折算回原版（在同一个任务里也会立即还原）' + [Environment]::NewLine + '· 任务总倍率 / 单任务覆盖：不再应用' + [Environment]::NewLine + '· 怪物增强（黄条变化 / 昏厥 / 防御 / 黄条锁定）：恢复原版' + [Environment]::NewLine + '· 任务替换：补丁撤销，不再强制替换任务' + [Environment]::NewLine + '· 残留的目标状态标记清零' + [Environment]::NewLine + [Environment]::NewLine + '【强制房主模式】房主是转让来的（自己是房主但 lobby owner 还是原房主）时，mod 会把你误判成客机、血量不生效；勾选此项后强制按房主处理（缩放+广播）。单机/自己开房时不需要勾。' + [Environment]::NewLine + [Environment]::NewLine + '用途：队友也安装了本模组时，关闭本机总开关可避免双重生效；也可随时一键恢复原版。' + [Environment]::NewLine + '注意：已经加到 boss 身上的永久攻击 Buff 无法撤销，需要等任务结束或重开游戏。' + [Environment]::NewLine + '保存后约 5 秒内生效（mod 每轮轮询读取）。'
    $optNote.Location = New-Object System.Drawing.Point(16, 134)
    $optNote.Size = New-Object System.Drawing.Size(650, 146)
    $optNote.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $optNote.ForeColor = [System.Drawing.Color]::DimGray
    $tabOpt.Controls.Add($optNote)
    $optSave = New-Object System.Windows.Forms.Button
    $optSave.Text = $T['optSave']
    $optSave.Location = New-Object System.Drawing.Point(16, 292)
    $optSave.Size = New-Object System.Drawing.Size(200, 36)
    $optSave.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabOpt.Controls.Add($optSave)
    $optStatus = New-Object System.Windows.Forms.Label
    $optStatus.Location = New-Object System.Drawing.Point(16, 338)
    $optStatus.Size = New-Object System.Drawing.Size(650, 22)
    $optStatus.ForeColor = [System.Drawing.Color]::DarkGreen
    $tabOpt.Controls.Add($optStatus)

    # ── 界面语言 ──
    $langLabel = New-Object System.Windows.Forms.Label
    $langLabel.Text = '界面语言 / Language / 言語'
    $langLabel.Location = New-Object System.Drawing.Point(16, 344)
    $langLabel.Size = New-Object System.Drawing.Size(240, 22)
    $langLabel.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabOpt.Controls.Add($langLabel)
    $cmbLang = New-Object System.Windows.Forms.ComboBox
    $cmbLang.Location = New-Object System.Drawing.Point(16, 370)
    $cmbLang.Size = New-Object System.Drawing.Size(240, 26)
    $cmbLang.DropDownStyle = [System.Windows.Forms.ComboBoxStyle]::DropDownList
    @('中文', 'English', '日本語') | ForEach-Object { [void]$cmbLang.Items.Add($_) }
    $cmbLang.SelectedIndex = $(switch ($uiLang) { 'en' { 1 } 'jp' { 2 } default { 0 } })
    $tabOpt.Controls.Add($cmbLang)
    $langNote = New-Object System.Windows.Forms.Label
    $langNote.Text = '切换后请关闭修改器再按 F2 重新打开（任务名清单也会一起切换成对应语言）。'
    $langNote.Location = New-Object System.Drawing.Point(16, 400)
    $langNote.Size = New-Object System.Drawing.Size(650, 22)
    $langNote.ForeColor = [System.Drawing.Color]::DimGray
    $langNote.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $tabOpt.Controls.Add($langNote)

    # ── 实验性：变身 Boss 联机广播 ──
    $chkTransformBroadcast = New-Object System.Windows.Forms.CheckBox
    $chkTransformBroadcast.Text = '【实验性】允许变身 Boss 联机时也广播血量（有概率崩游戏）'
    $chkTransformBroadcast.Location = New-Object System.Drawing.Point(16, 430)
    $chkTransformBroadcast.Size = New-Object System.Drawing.Size(650, 26)
    $chkTransformBroadcast.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9, [System.Drawing.FontStyle]::Bold)
    $chkTransformBroadcast.ForeColor = [System.Drawing.Color]::DarkRed
    $chkTransformBroadcast.Checked = $false
    try {
        if (Test-Path $runtimeConfigPath) {
            $tj = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $tj.TransformBossBroadcast) { $chkTransformBroadcast.Checked = [bool]$tj.TransformBossBroadcast }
        }
    } catch { }
    $tabOpt.Controls.Add($chkTransformBroadcast)
    $tfNote = New-Object System.Windows.Forms.Label
    $tfNote.Text = '开着：变身 Boss（如伊德[神威]）联机时也缩放并尝试广播，客机血条能同步；但变身瞬间有概率触发 0xC0000005 直接崩进程（C# 抓不住）。' + [Environment]::NewLine + '关着（默认）：联机时变身 Boss 只改房主本地血量，不广播 —— 队友血条不同步，但绝不崩。单机打永远不受影响。'
    $tfNote.Location = New-Object System.Drawing.Point(16, 460)
    $tfNote.Size = New-Object System.Drawing.Size(650, 44)
    $tfNote.ForeColor = [System.Drawing.Color]::DimGray
    $tfNote.Font = New-Object System.Drawing.Font('Microsoft YaHei', 8)
    $tabOpt.Controls.Add($tfNote)

    $optSaveFn = {
        try {
            $j = @{}
            if (Test-Path $runtimeConfigPath) {
                try { $old = Get-Content $runtimeConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json; foreach ($p in $old.PSObject.Properties) { $j[$p.Name] = $p.Value } } catch { }
            }
            $j['MasterEnable'] = [bool]$chkMaster.Checked
            $j['ForceHost'] = [bool]$chkForceHost.Checked
            $j['NoLinkBroadcast'] = [bool]$chkNoLinkBroadcast.Checked
            $j['Language'] = @('zh', 'en', 'jp')[$cmbLang.SelectedIndex]
            $j['TransformBossBroadcast'] = [bool]$chkTransformBroadcast.Checked
            # 无尽召唤石：勾选=把表放进 mod 的 data 目录，取消=删掉（都要重启游戏才生效）
            $summonDir = Join-Path $modDirPath 'GBFR\data\system\table'
            $summonDst = Join-Path $summonDir 'reward_summon.tbl'
            $summonSrc = Join-Path $modDirPath 'summon\reward_summon.tbl'
            try {
                if ($chkSummon.Checked) {
                    if (Test-Path $summonSrc) {
                        New-Item -ItemType Directory -Force -Path $summonDir | Out-Null
                        Copy-Item $summonSrc $summonDst -Force
                    }
                } elseif (Test-Path $summonDst) {
                    Remove-Item $summonDst -Force
                }
                $j['SummonDrop'] = [bool]$chkSummon.Checked
            } catch { }
            [IO.File]::WriteAllText($runtimeConfigPath, (ConvertTo-Json -InputObject $j -Depth 3), (New-Object Text.UTF8Encoding($false)))
            $optStatus.Text = if ($chkSummon.Checked) { '已保存；召唤石表已放入，重启游戏后生效' } else { '已保存；召唤石表已移除，重启游戏后失效' }
            Write-Log ("master enable = " + $chkMaster.Checked)

            # 语言变了就自动重启修改器（F2 只显示/隐藏窗口，不会重载语言）
            $newLang = @('zh', 'en', 'jp')[$cmbLang.SelectedIndex]
            if ($newLang -ne $uiLang) {
                $optStatus.Text = '语言已保存，正在重启修改器…'
                Write-Log ("language change " + $uiLang + " -> " + $newLang + ", restarting")
                try {
                    # 用 cmd 延迟 1 秒拉起新实例（等旧进程释放单实例锁）
                    $cmdLine = 'timeout /t 1 >nul & powershell -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $PSCommandPath + '"'
                    Start-Process -FilePath 'cmd.exe' -ArgumentList @('/c', $cmdLine) -WindowStyle Hidden
                } catch { }
                Start-Sleep -Milliseconds 300
                Stop-Process -Id $PID -Force
                return
            }
        } catch { $optStatus.Text = ('保存失败：' + $_.Exception.Message) }
    }
    $optSave.Add_Click($optSaveFn)


    # ── 血量显示 HUD 页 ──
    $tabHud = New-Object System.Windows.Forms.TabPage
    $tabHud.Text = $T['tabHud']
    $tabs.TabPages.Add($tabHud)

    $hudCfg = @{ enabled = $true; x = 14; y = 707; font = 15; color = '#FFFFFF'; outline = '#242424'; outlineWidth = 1 }
    try {
        if (Test-Path $hudConfigPath) {
            $hj = Get-Content $hudConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $hj.enabled) { $hudCfg.enabled = [bool]$hj.enabled }
            if ($null -ne $hj.x) { $hudCfg.x = [int]$hj.x }
            if ($null -ne $hj.y) { $hudCfg.y = [int]$hj.y }
            if ($null -ne $hj.font) { $hudCfg.font = [int]$hj.font }
            if ($hj.color) { $hudCfg.color = [string]$hj.color }
            if ($hj.outline) { $hudCfg.outline = [string]$hj.outline }
            if ($null -ne $hj.outlineWidth) { $hudCfg.outlineWidth = [int]$hj.outlineWidth }
        }
    } catch { }

    $chkHud = New-Object System.Windows.Forms.CheckBox
    $chkHud.Text = $T['chkHud']
    $chkHud.Location = New-Object System.Drawing.Point(16, 14)
    $chkHud.Size = New-Object System.Drawing.Size(640, 26)
    $chkHud.Font = New-Object System.Drawing.Font('Microsoft YaHei', 11, [System.Drawing.FontStyle]::Bold)
    $chkHud.Checked = [bool]$hudCfg.enabled
    $tabHud.Controls.Add($chkHud)

    $hudFontLabel = New-Object System.Windows.Forms.Label
    $hudFontLabel.Text = $T['lblFont']
    $hudFontLabel.Location = New-Object System.Drawing.Point(16, 48)
    $hudFontLabel.Size = New-Object System.Drawing.Size(60, 22)
    $tabHud.Controls.Add($hudFontLabel)
    $numHudFont = New-Object System.Windows.Forms.NumericUpDown
    $numHudFont.Location = New-Object System.Drawing.Point(80, 46)
    $numHudFont.Size = New-Object System.Drawing.Size(80, 24)
    $numHudFont.Minimum = 10
    $numHudFont.Maximum = 48
    $numHudFont.Value = [Math]::Max(10, [Math]::Min(48, [int]$hudCfg.font))
    $tabHud.Controls.Add($numHudFont)

    $hudXLabel = New-Object System.Windows.Forms.Label
    $hudXLabel.Text = $T['lblX']
    $hudXLabel.Location = New-Object System.Drawing.Point(180, 48)
    $hudXLabel.Size = New-Object System.Drawing.Size(60, 22)
    $tabHud.Controls.Add($hudXLabel)
    $numHudX = New-Object System.Windows.Forms.NumericUpDown
    $numHudX.Location = New-Object System.Drawing.Point(244, 46)
    $numHudX.Size = New-Object System.Drawing.Size(90, 24)
    $numHudX.Minimum = 0
    $numHudX.Maximum = 4000
    $numHudX.Value = [Math]::Max(0, [Math]::Min(4000, [int]$hudCfg.x))
    $tabHud.Controls.Add($numHudX)

    $hudYLabel = New-Object System.Windows.Forms.Label
    $hudYLabel.Text = $T['lblY']
    $hudYLabel.Location = New-Object System.Drawing.Point(350, 48)
    $hudYLabel.Size = New-Object System.Drawing.Size(60, 22)
    $tabHud.Controls.Add($hudYLabel)
    $numHudY = New-Object System.Windows.Forms.NumericUpDown
    $numHudY.Location = New-Object System.Drawing.Point(414, 46)
    $numHudY.Size = New-Object System.Drawing.Size(90, 24)
    $numHudY.Minimum = 0
    $numHudY.Maximum = 4000
    $numHudY.Value = [Math]::Max(0, [Math]::Min(4000, [int]$hudCfg.y))
    $tabHud.Controls.Add($numHudY)

    $hudColorLabel = New-Object System.Windows.Forms.Label
    $hudColorLabel.Text = $T['lblColor']
    $hudColorLabel.Location = New-Object System.Drawing.Point(16, 84)
    $hudColorLabel.Size = New-Object System.Drawing.Size(70, 22)
    $tabHud.Controls.Add($hudColorLabel)
    $hudColorTable = @('白色|#FFFFFF', '金色|#FFD700', '青色|#00E5FF', '绿色|#7CFC00', '红色|#FF5A3C', '紫色|#C77DFF')
    $cmbHudColor = New-Object System.Windows.Forms.ComboBox
    $cmbHudColor.Location = New-Object System.Drawing.Point(90, 82)
    $cmbHudColor.Size = New-Object System.Drawing.Size(140, 24)
    $cmbHudColor.DropDownStyle = [System.Windows.Forms.ComboBoxStyle]::DropDownList
    foreach ($c in $hudColorTable) { [void]$cmbHudColor.Items.Add($c.Split('|')[0]) }
    $preSel = 0
    for ($i = 0; $i -lt $hudColorTable.Count; $i++) {
        if ($hudColorTable[$i].Split('|')[1] -eq $hudCfg.color) { $preSel = $i; break }
    }
    $cmbHudColor.SelectedIndex = $preSel
    $tabHud.Controls.Add($cmbHudColor)

    $hudOutlineLabel = New-Object System.Windows.Forms.Label
    $hudOutlineLabel.Text = $T['lblOutline']
    $hudOutlineLabel.Location = New-Object System.Drawing.Point(250, 84)
    $hudOutlineLabel.Size = New-Object System.Drawing.Size(70, 22)
    $tabHud.Controls.Add($hudOutlineLabel)
    $hudOutlineTable = @('无描边|0', '细描边 1px|1', '粗描边 2px|2')
    $cmbHudOutline = New-Object System.Windows.Forms.ComboBox
    $cmbHudOutline.Location = New-Object System.Drawing.Point(324, 82)
    $cmbHudOutline.Size = New-Object System.Drawing.Size(140, 24)
    $cmbHudOutline.DropDownStyle = [System.Windows.Forms.ComboBoxStyle]::DropDownList
    foreach ($o in $hudOutlineTable) { [void]$cmbHudOutline.Items.Add($o.Split('|')[0]) }
    $preSel2 = 1
    for ($i = 0; $i -lt $hudOutlineTable.Count; $i++) {
        if ([int]$hudOutlineTable[$i].Split('|')[1] -eq [int]$hudCfg.outlineWidth) { $preSel2 = $i; break }
    }
    $cmbHudOutline.SelectedIndex = $preSel2
    $tabHud.Controls.Add($cmbHudOutline)

    $hudNote = New-Object System.Windows.Forms.Label
    $hudNote.Text = '在游戏画面上叠一个透明、点击穿透的血量窗口，显示每个大型目标（血量上限 ≥ 100 万）的当前血量 / 上限 / 百分比。' + [Environment]::NewLine +
        '· 只显示血量上限 100 万以上的目标（自动过滤杂兵）' + [Environment]::NewLine +
        '· 多个 Boss 时按血量上限从高到低排列，最多 4 行；行数变化时窗口向上扩展' + [Environment]::NewLine +
        '· 血量 ≤ 50% 显示金色，≤ 25% 显示橙红色（不受上面「文字颜色」影响）' + [Environment]::NewLine +
        '· X/Y 是屏幕像素坐标；不同分辨率下如果偏了直接改这两个值' + [Environment]::NewLine +
        '· 保存后修改会自动重启 HUD 进程，约 1~2 秒生效；关掉开关会直接关闭 HUD' + [Environment]::NewLine + [Environment]::NewLine +
        '【说明】HUD 由独立的 PowerShell 进程绘制，不在游戏进程内，退出游戏会自动关闭，不会影响游戏稳定性。'
    $hudNote.Location = New-Object System.Drawing.Point(16, 118)
    $hudNote.Size = New-Object System.Drawing.Size(650, 140)
    $hudNote.Font = New-Object System.Drawing.Font('Microsoft YaHei', 9)
    $hudNote.ForeColor = [System.Drawing.Color]::DimGray
    $tabHud.Controls.Add($hudNote)

    $hudSave = New-Object System.Windows.Forms.Button
    $hudSave.Text = $T['hudSave']
    $hudSave.Location = New-Object System.Drawing.Point(16, 268)
    $hudSave.Size = New-Object System.Drawing.Size(220, 36)
    $hudSave.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10, [System.Drawing.FontStyle]::Bold)
    $tabHud.Controls.Add($hudSave)
    $hudPreview = New-Object System.Windows.Forms.Button
    $hudPreview.Text = $T['hudPreview']
    $hudPreview.Location = New-Object System.Drawing.Point(250, 268)
    $hudPreview.Size = New-Object System.Drawing.Size(140, 36)
    $hudPreview.Font = New-Object System.Drawing.Font('Microsoft YaHei', 10)
    $tabHud.Controls.Add($hudPreview)
    $hudStatus = New-Object System.Windows.Forms.Label
    $hudStatus.Location = New-Object System.Drawing.Point(16, 314)
    $hudStatus.Size = New-Object System.Drawing.Size(650, 22)
    $hudStatus.ForeColor = [System.Drawing.Color]::DarkGreen
    $tabHud.Controls.Add($hudStatus)

    $hudSaveFn = {
        try {
            $col = [string]$hudColorTable[$cmbHudColor.SelectedIndex].Split('|')[1]
            $ow = [int]$hudOutlineTable[$cmbHudOutline.SelectedIndex].Split('|')[1]
            $obj = [ordered]@{
                enabled      = [bool]$chkHud.Checked
                x            = [int]$numHudX.Value
                y            = [int]$numHudY.Value
                font         = [int]$numHudFont.Value
                color        = $col
                outline      = '#242424'
                outlineWidth = $ow
            }
            [IO.File]::WriteAllText($hudConfigPath, (ConvertTo-Json -InputObject $obj -Depth 3), (New-Object Text.UTF8Encoding($false)))
            $hudStatus.Text = '已保存，正在重启 HUD…'
            # 立刻重启 HUD 进程（杀掉按 gbfr_hud 标记的旧进程）
            $hudScript = Join-Path $PSScriptRoot 'gbfr_hud.ps1'
            if (-not (Test-Path $hudScript)) { $hudScript = Join-Path $PSScriptRoot '..\hud\gbfr_hud.ps1' }
            Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
                Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -match 'gbfr_hud' } |
                ForEach-Object { try { Stop-Process -Id $_.ProcessId -Force -ErrorAction Stop } catch { } }
            if ($chkHud.Checked -and (Test-Path $hudScript)) {
                Start-Sleep -Milliseconds 300
                $psi2 = New-Object System.Diagnostics.ProcessStartInfo
                $psi2.FileName = 'powershell.exe'
                $psi2.Arguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $hudScript + '"'
                $psi2.UseShellExecute = $false
                $psi2.CreateNoWindow = $true
                [void][System.Diagnostics.Process]::Start($psi2)
                $hudStatus.Text = '已保存，HUD 已重启'
            } elseif (-not $chkHud.Checked) {
                $hudStatus.Text = '已保存，HUD 已关闭'
            } else {
                $hudStatus.Text = ('已保存，但找不到 HUD 脚本: ' + $hudScript)
            }
            Write-Log ('hud config saved enabled=' + $chkHud.Checked + ' x=' + $numHudX.Value + ' y=' + $numHudY.Value + ' font=' + $numHudFont.Value + ' color=' + $col + ' outline=' + $ow)
        } catch { $hudStatus.Text = ('保存失败：' + $_.Exception.Message) }
    }
    $hudSave.Add_Click($hudSaveFn)
    $hudPreview.Add_Click({
        try {
            $hudScript = Join-Path $PSScriptRoot 'gbfr_hud.ps1'
            if (-not (Test-Path $hudScript)) { $hudScript = Join-Path $PSScriptRoot '..\hud\gbfr_hud.ps1' }
            if (Test-Path $hudScript) {
                # 预览 = 重启：先杀掉已经在跑的 HUD，否则会叠出第二个窗口（文字重影）
                Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
                    Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -match 'gbfr_hud' } |
                    ForEach-Object { try { Stop-Process -Id $_.ProcessId -Force -ErrorAction Stop } catch { } }
                Start-Sleep -Milliseconds 300
                $psi3 = New-Object System.Diagnostics.ProcessStartInfo
                $psi3.FileName = 'powershell.exe'
                $psi3.Arguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $hudScript + '"'
                $psi3.UseShellExecute = $false
                $psi3.CreateNoWindow = $true
                [void][System.Diagnostics.Process]::Start($psi3)
                $hudStatus.Text = '已重启 HUD（预览，同时只有一个）'
                Write-Log 'hud preview: restarted single instance'
            } else { $hudStatus.Text = '找不到 HUD 脚本' }
        } catch { $hudStatus.Text = ('预览失败：' + $_.Exception.Message) }
    })



    $script:exiting = $false
    $form.Add_Shown({
        if ($Hidden) { $form.Hide(); Write-Log 'started hidden (F2 to show)' }
    })

    $form.Add_FormClosing({
        param($sender, $e)
        if (-not $script:exiting) {
            $e.Cancel = $true
            $form.Hide()
            Write-Log 'closed to tray (X = hide)'
        } else {
            $gameTimer.Stop()
        }
    })

    Write-Log 'running'

    $script:sawGame = $false
    $script:startTicks = [Environment]::TickCount64
    $gameTimer = New-Object System.Windows.Forms.Timer
    $gameTimer.Interval = 1000
    $gameTimer.Add_Tick({
        $game = Get-Process granblue_fantasy_relink -ErrorAction SilentlyContinue
        if ($game) { $script:sawGame = $true }
        elseif ($script:sawGame) { Write-Log 'game exited, exiting picker'; $script:exiting = $true; [System.Windows.Forms.Application]::Exit() }
        elseif (([Environment]::TickCount64 - $script:startTicks) -gt 90000) { Write-Log 'game never started, exiting picker'; $script:exiting = $true; [System.Windows.Forms.Application]::Exit() }
    })
    $gameTimer.Start()
    [System.Windows.Forms.Application]::Run($form)
} catch {
    Write-Log "FATAL: $($_.Exception.Message)"
    Write-Log $_.ScriptStackTrace
}



