using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;

namespace GbfrDbgQuestWatch
{
    /// <summary>
    /// v9 quest switcher + per-difficulty enemy health scaling.
    /// - Forces the random-quest picked quest id to the configured target (3s window).
    /// - F2 shows/hides the external picker.
    /// - Health scaling: hooks the game's entity init and multiplies enemy max/current HP
    ///   based on the current quest's difficulty (DIF_xx), using the extracted quest table.
    /// Offsets from AutoDirector BuildProfile:
    ///   QuestSlot = moduleBase + 130366768, QuestIdOffset = 3528,
    ///   entity HP at actor + 352 (current, maximum as two ulongs), Init hook at RVA 11799328.
    /// </summary>
    public class Mod : IMod
    {
        private IModLoader _loader;
        private IModConfig _modConfig;
        private string _logPath;
        private static readonly object _lock = new object();
        private Timer _timer;
        private IntPtr _process;
        private long _base;
        private long _pollCount;
        private bool _checked;
        private bool _enable = true;
        private uint _targetQuestId = 0x0040A330;
        private bool _hotkeyDown;
        private long _lastPickerToggle = 0;
        private uint _lastQid;
        private uint _entryQid;
        private bool _isRandomQuest;
        private long _taskStartTicks;
        private string _modDir;
        private DateTime _cfgLastWrite;
        private string _cfgContent;

        // health scaling
        private Reloaded.Hooks.Definitions.IReloadedHooks _hooks;
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void InitFn(IntPtr actor, int parameter);
        private IHook<InitFn> _initHook;
        private Dictionary<string, string> _questDif = new Dictionary<string, string>();
        private readonly HashSet<IntPtr> _scaledActors = new HashSet<IntPtr>();
        private bool _healthScale = true;
        private volatile bool _masterEnabled = true;
        private bool _overrideNormal;
        private double _defenseApplied = -1;
        private Config _config;
        // ── monster enhance (global live) ──
        private sealed class RuntimeConfig
        {
            public double MonsterHp { get; set; } = 1.0;
            /// <summary>界面语言（zh / en / jp），决定 HUD 显示的敌人名字用哪张表。</summary>
            public string Language { get; set; } = "zh";
            public double OdRate { get; set; } = 1.0;
            public double BreakDamage { get; set; } = 1.0;
            public double Defense { get; set; } = 1.0;
            public double Stun { get; set; } = 100.0;
            public double StunCooldown { get; set; } = 1.0;   // 昏厥冷却时长倍率（0=无冷却, 1=原版）
            public double MonsterDamage { get; set; } = 1.0;
            public int OverdriveState { get; set; }
            public bool CapturePackets { get; set; }
            // 联机诊断钩子开关（默认全关；排查联机问题时在「检测」页逐个打开定位）
            public bool DiagLobby { get; set; }
            public bool DiagChgMatch { get; set; }
            public bool DiagSetMatchMode { get; set; }
            public bool DiagWrapSend { get; set; }
            public bool DiagVeh { get; set; }
            // 强制房主模式：房主转让后 PlayFab lobby owner 可能不刷新，勾选后按房主处理（缩放+广播）
            public bool ForceHost { get; set; }
            // 临时测试开关：联机时不广播血量（排查队友变身/结算异常）
            public bool NoLinkBroadcast { get; set; }
            // 总开关：false = 本模组所有功能不生效（并把运行时 patch 尽量还原原版）
            public bool MasterEnable { get; set; } = true;
            // 掉落改写：按难度档的开关（默认开），单任务覆盖里的 Drop 优先于这里
            public bool DropEasy { get; set; } = true;
            public bool DropHard { get; set; } = true;
            public bool DropZakka { get; set; } = true;
            public bool DropChaos { get; set; } = true;
            public bool DropEndless { get; set; } = true;
            public double HealthEasy { get; set; } = 20000.0;
            public double HealthHard { get; set; } = 500.0;
            public double HealthZakka { get; set; } = 50.0;
            public double HealthChaos { get; set; } = 1.5;
            public double HealthZero { get; set; } = 3.5;
            public double DamageEasy { get; set; } = 150.0;
            public double DamageHard { get; set; } = 35.0;
            public double DamageZakka { get; set; } = 4.0;
            public double DamageChaos { get; set; } = 1.05;
            public double DamageZero { get; set; } = 1.0;
            public double HealthEndless { get; set; } = 1.0;
            public double DamageEndless { get; set; } = 1.0;
            // 基础昏厥积累百分比（100 = 原版；10 = 积累只剩 10%，即扎斯巴那档；1~100，越小越难昏厥）
            public double StunEasy { get; set; } = 100.0;
            public double StunHard { get; set; } = 100.0;
            public double StunZakka { get; set; } = 100.0;
            public double StunChaos { get; set; } = 100.0;
            public double StunZero { get; set; } = 100.0;
            public double StunEndless { get; set; } = 100.0;
            // 昏厥冷却倍率（1 = 原版；0 = 无冷却；0~5），按任务难度档
            public double StunCdEasy { get; set; } = 1.0;
            public double StunCdHard { get; set; } = 1.0;
            public double StunCdZakka { get; set; } = 1.0;
            public double StunCdChaos { get; set; } = 1.0;
            public double StunCdZero { get; set; } = 1.0;
            public double StunCdEndless { get; set; } = 1.0;
            // OD 减伤倍率 / 破防伤害倍率（1 = 原版），按任务难度档
            public double OdRateEasy { get; set; } = 1.0;
            public double OdRateHard { get; set; } = 1.0;
            public double OdRateZakka { get; set; } = 1.0;
            public double OdRateChaos { get; set; } = 1.0;
            public double OdRateZero { get; set; } = 1.0;
            public double OdRateEndless { get; set; } = 1.0;
            public double BreakDamageEasy { get; set; } = 1.0;
            public double BreakDamageHard { get; set; } = 1.0;
            public double BreakDamageZakka { get; set; } = 1.0;
            public double BreakDamageChaos { get; set; } = 1.0;
            public double BreakDamageZero { get; set; } = 1.0;
            public double BreakDamageEndless { get; set; } = 1.0;
            // Boss 出招冷却倍率（1 = 原版；<1 = 冷却缩短、出招更勤；>1 = 冷却变长、更懒），按任务难度档 + 全局微调
            public double BossCool { get; set; } = 1.0;
            public double BossCoolEasy { get; set; } = 1.0;
            public double BossCoolHard { get; set; } = 1.0;
            public double BossCoolZakka { get; set; } = 1.0;
            public double BossCoolChaos { get; set; } = 1.0;
            public double BossCoolZero { get; set; } = 1.0;
            public double BossCoolEndless { get; set; } = 1.0;

            // 变身 boss（会变身的那只）要不要也缩放血量。
            //   true  = 缩放但不广播（2026-11-22 验证过的老行为：房主有血量，客机血条不同步、可能卡变身动画）
            //   false = 完全不缩放（房主客机都原版，不崩不卡，但 boss 很脆）
            // 广播这条路走不通：变身期调原生 SendBoth/SendMax 会 0xC0000005，C# 抓不住，进程直接没了。
            public bool TransformBossHp { get; set; } = true;
            // 【实验性·默认关】变身 boss 联机时是否也尝试缩放 + 广播。
            //   false = 联机时跳过（现状：安全、但队友血条不同步）
            //   true  = 联机也缩放并走「加强校验」的广播路径（校验 netComp vtable + 变身检测），
            //           仍然有概率 0xC0000005 直接把进程打没 —— 只有在你明确知道风险时才开。
            public bool TransformBossBroadcast { get; set; } = false;
            // ── Zero 试炼物件血量（单位：万，和路西法狂攻 mod 一致）──
            public bool ZeroOrbOverride { get; set; } = true;    // 试炼球血量是否修改（false = 完全不动，用于对照排查同步问题）
            public double ZeroOrbHpW { get; set; } = 200;         // 试炼球（200 万）
            public double ZeroSwordAW { get; set; } = 7000;       // 试炼三剑 A（7000 万）
            public double ZeroSwordBW { get; set; } = 11000;      // 试炼三剑 B（1.1 亿）
            public double ZeroSwordCW { get; set; } = 9000;       // 试炼三剑 C（9000 万）
            public double ZeroEndSwordAW { get; set; } = 24500;   // 终焉三剑 A（2.45 亿）
            public double ZeroEndSwordBW { get; set; } = 38500;   // 终焉三剑 B（3.85 亿）
            public double ZeroEndSwordCW { get; set; } = 31500;   // 终焉三剑 C（3.15 亿）
            public bool ZeroSwordRandom { get; set; } = false;    // 试炼三剑血量随机分配（默认关：按 A/B/C 顺序分配）
            public bool ZeroSwordOverride { get; set; } = true;   // 试炼/终焉三剑血量是否修改（false = 完全不动）
            public static RuntimeConfig Load(string dir)
            {
                try
                {
                    string p = Path.Combine(dir, "RuntimeConfig.json");
                    if (!File.Exists(p)) return new RuntimeConfig();
                    return JsonSerializer.Deserialize<RuntimeConfig>(File.ReadAllText(p),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new RuntimeConfig();
                }
                catch { return new RuntimeConfig(); }
            }
        }

        private RuntimeConfig _rt = new RuntimeConfig();
        private void InitMonsterEnhance(string cfgDir)
        {
            try
            {
                _rt = RuntimeConfig.Load(cfgDir);
                _lastRtTicks = Environment.TickCount64;
            }
            catch { }
            // resolve defense_multiplier AOB once
            try
            {
                if (_defensePatchAddr == 0)
                {
                    _defensePatchAddr = ScanTextForPattern(new byte[] { 0x8B, 0x86, 0xD4, 0x00, 0x00, 0x00, 0x3D, 0x00, 0xE1, 0xF5, 0x05 }, 6);
                    if (_defensePatchAddr != 0) Log("defense_multiplier AOB resolved at 0x" + _defensePatchAddr.ToString("X"));
                    else Log("defense_multiplier AOB not found");
                }
            }
            catch (Exception ex) { Log("defense AOB failed: " + ex.Message); }
            InitOdState();
            InitMonsterHooks();
            _masterEnabled = _rt.MasterEnable;
            ApplyDefensePatch();
            _capturePackets = _rt.CapturePackets;
            _diagLobby = _rt.DiagLobby;
            _diagChgMatch = _rt.DiagChgMatch;
            _diagSetMatchMode = _rt.DiagSetMatchMode;
            _diagWrapSend = _rt.DiagWrapSend;
            _diagVeh = _rt.DiagVeh;
            _forceHost = _rt.ForceHost;
            _noLinkBroadcast = _rt.NoLinkBroadcast;
            PatchOdState(_masterEnabled ? _rt.OverdriveState : 0);
            ApplyHp2(1.0); // 停用：血量统一走原生 setter + 同步
            ApplyDmg2(1.0); // 停用：该站点是 HP 设置函数(SetBoth)，不是伤害；boss 伤害走永久攻击 Buff
            ApplyStun(1.0); // 已停用：昏厥积累改走 10A 代码注入（ApplyStunGain）
            ApplyStunCooldown(1.0); // 昏厥冷却倍率：启动时任务外，先还原（进任务时按任务档应用）
            ApplyStunGain(1.0); // 昏厥积累倍率：启动时任务外，先还原
            ApplyMonsterDamage(1.0); // 怪物伤害倍率：启动时任务外，先还原
            ApplyOdRate(_masterEnabled ? _rt.OdRate : 1.0, _masterEnabled ? _rt.BreakDamage : 1.0);
        }

        private long ScanTextForPattern(byte[] pattern, int offset)
        {
            try
            {
                byte[] data = GetExeBytes();
                if (data.Length == 0) return 0;
                int end = data.Length - pattern.Length;
                for (int i = 0; i <= end; i++)
                {
                    bool ok = true;
                    for (int j = 0; j < pattern.Length; j++)
                    {
                        if (data[i + j] != pattern[j]) { ok = false; break; }
                    }
                    if (ok)
                    {
                        // file offset -> RVA: .text VA=0x1000 Raw=0x400
                        long fileOff = i + offset;
                        long rva = fileOff - 0x400 + 0x1000;
                        return _base + rva;
                    }
                }
            }
            catch (Exception ex) { Log("scan failed: " + ex.Message); }
            return 0;
        }

        private void ApplyDefensePatch()
        {
            if (_defensePatchAddr == 0) return;
            try
            {
                double mult = _masterEnabled ? _rt.Defense : 1.0;
                if (mult < 0.1) mult = 0.1;
                if (mult > 5.0) mult = 5.0;
                if (Math.Abs(mult - _defenseApplied) < 0.001) return;
                // safety: verify we are patching the right site
                byte[] orig = new byte[5];
                if (!ReadProcessMemory(_process, (IntPtr)_defensePatchAddr, orig, 5, out int r0) || r0 != 5) { Log("defense verify read failed"); return; }
                if (orig[0] != 0x3D) { Log("defense original bytes mismatch, skip"); return; }
                uint newValue = (uint)(0x05F5E100 * mult);
                byte[] bytes = new byte[5] { 0x3D, 0, 0, 0, 0 };
                BitConverter.GetBytes(newValue).CopyTo(bytes, 1);
                uint oldProt;
                VirtualProtect((IntPtr)_defensePatchAddr, (UIntPtr)5, PAGE_EXECUTE_READWRITE, out oldProt);
                bool wpOk = WriteProcessMemory(_process, (IntPtr)_defensePatchAddr, bytes, 5, out int w);
                VirtualProtect((IntPtr)_defensePatchAddr, (UIntPtr)5, oldProt, out _);
                if (wpOk && w == 5)
                {
                    // verify
                    byte[] check = new byte[5];
                    if (ReadProcessMemory(_process, (IntPtr)_defensePatchAddr, check, 5, out int r) && r == 5 && check[0] == 0x3D)
                    {
                        _defenseApplied = mult;
                        Log("DEFENSE patch applied x" + mult.ToString("0.0") + " -> 0x" + newValue.ToString("X"));
                    }
                }
            }
            catch (Exception ex) { Log("defense patch failed: " + ex.Message); }
        }
        private long _lastRtTicks;
        private long _defensePatchAddr; // resolved AOB address for defense_multiplier
        // ── monster_hp hook (live global multiplier) ──
        // AOB: 48 8B 41 10 45 31 C9 48 29 D0 4C 0F 43 C8 B8 01 00 00 00 49 0F 47 C1 45 85 C0 49 0F 44 C1 48 89 41 10 C3
        // hook at the "48 89 41 10 C3" (mov [rcx+0x10], rax; ret) write
        private IntPtr _hpWriteAddr; // absolute address of the mov instruction
        private double _hpApplied = 1.0;

        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);
        private const uint PAGE_EXECUTE_READWRITE = 0x40;

        private bool PatchHpWrite(double mult)
        {
            if (_hpWriteAddr == IntPtr.Zero) return false;
            if (Math.Abs(mult - _hpApplied) < 0.01) return true;
            try
            {
                // simple approach: if mult is an integer, replace "mov [rcx+0x10],rax" with
                // "imul rax, rax, N; mov [rcx+0x10], rax" (rewrite 5 bytes with a cave jump is complex;
                // instead we scale rax using a fixed 5-byte imul rax,rax,imm32: 48 69 C0 imm32 (6 bytes) - too long.
                // Use: 48 6B C0 imm8 (4 bytes: imul rax,rax,imm8) + then need mov 4 bytes -> 8 bytes total.
                // 5-byte mov + 4-byte padding at "mov [rcx+0x10],rax" replaced with:
                //   48 6B C0 N     (imul rax, rax, N)  4 bytes
                //   48 89 41 10    (mov [rcx+0x10], rax) 4 bytes
                //   C3             (ret) 1 byte  -> 9 bytes total; original was 5 + ret 1 = 6 bytes + 1 pad?
                // The original site: 48 89 41 10 C3 = 5 bytes; we need 9 bytes.
                // Safer: only support integer multipliers 1-10 via imm8 and skip (log unsupported) otherwise.
                int n = (int)Math.Round(mult);
                if (Math.Abs(mult - n) > 0.05 || n < 1 || n > 100) { Log("HP hook skipped: only integer 1-100 supported"); return false; }
                byte[] patch = new byte[9];
                patch[0] = 0x48; patch[1] = 0x6B; patch[2] = 0xC0; patch[3] = (byte)n; // imul rax, rax, N
                patch[4] = 0x48; patch[5] = 0x89; patch[6] = 0x41; patch[7] = 0x10;      // mov [rcx+0x10], rax
                patch[8] = 0xC3;                                                           // ret
                // need 9 bytes; original function has C3 at +5 then padding? check original bytes length
                uint old;
                VirtualProtect(_hpWriteAddr, (UIntPtr)9, PAGE_EXECUTE_READWRITE, out old);
                WriteProcessMemory(_process, _hpWriteAddr, patch, 9, out int w);
                VirtualProtect(_hpWriteAddr, (UIntPtr)9, old, out _);
                if (w == 9)
                {
                    _hpApplied = mult;
                    Log("HP hook applied x" + n);
                    return true;
                }
            }
            catch (Exception ex) { Log("HP hook failed: " + ex.Message); }
            return false;
        }


        // （奥义接续/ SBA chain 功能已移除：该 AOB 特征不唯一、RVA 校验始终不匹配，
        //   从未真正生效；且可能干扰奥义连锁，按需求整体删除。）

        // overdrive_state (direct cmp patch, safe)
        // AOB: 8B 46 10 83 F8 03 ... (cmp eax, 3)
        private long _odStateAddr;
        private int _odStateApplied = 0;

        private void InitOdState()
        {
            if (_odStateAddr != 0) return;
            try
            {
                long addr = ScanTextForPattern(new byte[] { 0x8B, 0x46, 0x10, 0x83, 0xF8, 0x03 }, 3);
                if (addr != 0) { _odStateAddr = addr; Log("OD state AOB resolved at 0x" + addr.ToString("X")); }
                else Log("OD state AOB not found");
            }
            catch (Exception ex) { Log("OD state AOB failed: " + ex.Message); }
        }

        private void PatchOdState(int state)
        {
            if (_odStateAddr == 0) return;
            if (state < 0 || state > 3) return;
            int effective = (state == 0) ? 3 : state;
            if (effective == _odStateApplied) return;
            try
            {
                // safety: verify original cmp bytes
                byte[] orig = new byte[3];
                if (!ReadProcessMemory(_process, (IntPtr)_odStateAddr, orig, 3, out int r0) || r0 != 3) { Log("OD state verify read failed"); return; }
                if (orig[0] != 0x83 || orig[1] != 0xF8 || orig[2] != 0x03) { Log("OD state original bytes mismatch, skip"); return; }
                byte[] bytes = new byte[] { 0x83, 0xF8, (byte)effective };
                uint oldProt;
                VirtualProtect((IntPtr)_odStateAddr, (UIntPtr)3, PAGE_EXECUTE_READWRITE, out oldProt);
                bool ok = WriteProcessMemory(_process, (IntPtr)_odStateAddr, bytes, 3, out int w);
                VirtualProtect((IntPtr)_odStateAddr, (UIntPtr)3, oldProt, out _);
                if (ok && w == 3)
                {
                    _odStateApplied = effective;
                    Log("OD state patched to " + effective);
                }
            }
            catch (Exception ex) { Log("OD state patch failed: " + ex.Message); }
        }
        private void InitHpHook()
        {
            if (_hpWriteAddr != IntPtr.Zero) return;
            try
            {
                long addr = ScanTextForPattern(new byte[] { 0x48, 0x8B, 0x41, 0x10, 0x45, 0x31, 0xC9, 0x48, 0x29, 0xD0, 0x4C, 0x0F, 0x43, 0xC8, 0xB8, 0x01, 0x00, 0x00, 0x00, 0x49, 0x0F, 0x47, 0xC1, 0x45, 0x85, 0xC0, 0x49, 0x0F, 0x44, 0xC1, 0x48, 0x89, 0x41, 0x10, 0xC3 }, 0x1E);
                if (addr != 0) { _hpWriteAddr = (IntPtr)addr; Log("HP hook AOB resolved at 0x" + addr.ToString("X")); }
                else Log("HP hook AOB not found");
            }
            catch (Exception ex) { Log("HP AOB failed: " + ex.Message); }
        }


        // ══════════ monster enhance v2: cave hooks (safe, verified) ══════════
        private static byte[] _exeBytes;
        private static byte[] GetExeBytes()
        {
            if (_exeBytes == null)
            {
                try { _exeBytes = File.ReadAllBytes(Process.GetCurrentProcess().MainModule.FileName); }
                catch { _exeBytes = new byte[0]; }
            }
            return _exeBytes;
        }

        private long ScanTextForPatternMasked(byte[] pattern, bool[] mask, int offset)
        {
            try
            {
                byte[] data = GetExeBytes();
                if (data.Length == 0) return 0;
                int end = data.Length - pattern.Length;
                for (int i = 0; i <= end; i++)
                {
                    if (data[i] != pattern[0]) continue;
                    bool ok = true;
                    for (int j = 1; j < pattern.Length; j++)
                    {
                        if (mask[j] && data[i + j] != pattern[j]) { ok = false; break; }
                    }
                    if (ok)
                    {
                        long fileOff = i + offset;
                        return _base + (fileOff - 0x400 + 0x1000);
                    }
                }
            }
            catch (Exception ex) { Log("masked scan failed: " + ex.Message); }
            return 0;
        }

        [DllImport("kernel32.dll")]
        private static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);
        private const uint MEM_RELEASE = 0x8000;

        private long AllocNear(long site, int size)
        {
            long baseAddr = site & ~0xFFFFL;
            for (long step = 0x10000; step < 0x8000000L; step += 0x10000)
            {
                long a = baseAddr + step;
                IntPtr p = VirtualAlloc((IntPtr)a, (UIntPtr)(long)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                if (p != IntPtr.Zero) return p.ToInt64();
                long b = baseAddr - step;
                if (b > 0x10000)
                {
                    p = VirtualAlloc((IntPtr)b, (UIntPtr)(long)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                    if (p != IntPtr.Zero) return p.ToInt64();
                }
            }
            IntPtr q = VirtualAlloc(IntPtr.Zero, (UIntPtr)(long)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            return q.ToInt64();
        }

        private bool WriteMem(long addr, byte[] bytes)
        {
            try
            {
                uint old;
                VirtualProtect((IntPtr)addr, (UIntPtr)bytes.Length, PAGE_EXECUTE_READWRITE, out old);
                bool ok = WriteProcessMemory(_process, (IntPtr)addr, bytes, bytes.Length, out int w);
                VirtualProtect((IntPtr)addr, (UIntPtr)bytes.Length, old, out _);
                return ok && w == bytes.Length;
            }
            catch { return false; }
        }

        private byte[] ReadMem(long addr, int len)
        {
            byte[] b = new byte[len];
            if (!ReadProcessMemory(_process, (IntPtr)addr, b, len, out int r) || r != len) return null;
            return b;
        }

        // ══════════ 2.1.1.0 教训：地址失效防护 ══════════
        // 游戏更新重编译 exe 后，硬编码 RVA 会指到函数中间的任意指令上。
        // CreateHook 对非入口地址照样会生成 trampoline（复制错的指令 + 写跳转），
        // 游戏一跑到那里就 coreclr 0x80131506 直接崩进程，日志里还看不出原因。
        // 这里用保守的"函数序言"检测：不像函数开头就不挂，宁可功能失效也不拖崩游戏。
        private static bool LooksLikeFunctionPrologue(byte[] b)
        {
            if (b == null || b.Length < 4) return false;
            // 经典的 push 栈帧
            if (b[0] == 0x55 || b[0] == 0x56 || b[0] == 0x57 || b[0] == 0x53) return true;  // push rbp/rsi/rdi/rbx
            if (b[0] == 0x41 && (b[1] == 0x54 || b[1] == 0x55 || b[1] == 0x56 || b[1] == 0x57)) return true; // push r12-r15
            if (b[0] == 0x40 && (b[1] == 0x53 || b[1] == 0x55 || b[1] == 0x56 || b[1] == 0x57)) return true;
            // 先开栈再压寄存器
            if (b[0] == 0x48 && b[1] == 0x83 && b[2] == 0xEC) return true;  // sub rsp, imm8
            if (b[0] == 0x48 && b[1] == 0x81 && b[2] == 0xEC) return true;  // sub rsp, imm32
            // mov [rsp+xx], rbx/rsi/rdi（home 参数）
            if (b[0] == 0x48 && b[1] == 0x89 && (b[2] == 0x5C || b[2] == 0x74 || b[2] == 0x7C) && b[3] == 0x24) return true;
            // 帧指针技巧
            if (b[0] == 0x48 && b[1] == 0x8B && b[2] == 0xC4) return true;  // mov rax, rsp
            if (b[0] == 0x4C && b[1] == 0x8B && b[2] == 0xDC) return true;  // mov r11, rsp
            // 极简 setter：mov [rcx+imm8], rdx; ret（SetMax / SetCurrent / SetBoth 这类小叶子函数，
            // 2.1.1 里它们是 mov [rcx+0x18/0x10],rdx; ret 的独立入口，没有标准序言）
            if (b[0] == 0x48 && b[1] == 0x89 && b[2] == 0x51 && b[4] == 0xC3) return true;
            if (b[0] == 0xC3) return true;                                  // ret（空函数）
            return false;
        }

        private bool CanHookAt(long rva, string tag)
        {
            try
            {
                byte[] b = ReadMem(_base + rva, 12);
                if (b == null) { Log(tag + " SKIPPED: RVA 0x" + rva.ToString("X") + " 不可读"); return false; }
                if (!LooksLikeFunctionPrologue(b))
                {
                    Log(tag + " SKIPPED: RVA 0x" + rva.ToString("X") + " 不像函数入口（游戏可能又更新了）—— 该功能本次失效，但不会崩");
                    return false;
                }
                return true;
            }
            catch (Exception ex) { Log(tag + " 校验异常: " + ex.Message); return false; }
        }

        private long _hp2Site, _hp2Cave, _dmg2Site, _dmg2Cave, _stunSite, _stunCave, _odrSite, _odrCave;
        private bool _hp2Hooked, _dmg2Hooked, _stunHooked, _odrHooked;
        private byte[] _hp2Orig, _dmg2Orig, _stunOrig, _odrOrig;
        private double _hp2Applied = 1.0, _dmg2Applied = 1.0, _odrApplied = 1.0, _brkApplied = 1.0;
        private long _odrMultMem;   // 黄条倍率（int64）在 cave 里的地址
        private long _odrSubSite;   // 黄条减少函数（破防）站点
        private long _odrSubCave;   // 黄条减少 cave
        private long _odrSubMultMem;// 黄条减少倍率（int64）在 cave 里的地址
        private bool _odrSubHooked; // 黄条减少是否已 hook
        private byte[] _odrSubOrig; // 黄条减少原始字节
        private int _odrNegSeen;    // 诊断：负向（黄条向左/破防）路径执行次数
        private int _odrPosSeen;    // 诊断：正向（黄条向右/OD）路径执行次数
        private int _odrSubSeen;    // 诊断：黄条减少函数调用次数
        private long _odrCallerSeen;// 诊断：黄条增加函数的调用者返回地址
        private long _odrVtSeen;    // 诊断：上次记录的黄条对象 vtable
        private volatile bool _hpBarWatchArmed;    // 诊断：黄条写断点已武装
        private long _hpBarLastRcx;                // 诊断：上次记录的黄条对象地址
        private readonly System.Collections.Generic.HashSet<long> _hpBarRips = new System.Collections.Generic.HashSet<long>();
        // 昏厥槽上限方案：捕获昏厥组件的 rsi，再把 [rsi+0x64]（上限）×槽量倍率
        private long _stunRsiMem;
        private long _stunDumpAt = 0;
        private readonly float[] _stunDumpPrev = new float[256];
        private bool _stunPtrLogged = false;
        private bool _stunDumpFailLogged = false;
        private long _stunDumpLastLog;      // STUN_WIN 诊断日志节流（原来每个变化就写，日志会涨到几十 MB）
        private long _odrCntLastLog;        // ODR_CNT 诊断日志节流
        private bool _stunRsiLogged;
        private bool _stunRsiBadLogged;
        private double _stunSlotApplied = 1.0;
        private readonly System.Collections.Generic.Dictionary<long, (float Base, float Applied)> _stunCaps
            = new System.Collections.Generic.Dictionary<long, (float Base, float Applied)>();
        // 昏厥冷却倍率：10B 站点 vmovss [rbx+0x800],xmm0（xmm0 来自 [rbx+0x7FC]）
        // hook 后把写入值乘倍率；倍率=1 时还原
        private long _stunCdSite, _stunCdCave, _stunCdMultMem;
        private bool _stunCdHooked;
        private byte[] _stunCdOrig;
        private double _stunCdApplied = 1.0;
        private double _stunCdCached = 1.0;   // 当前任务生效的昏厥冷却倍率（1 = 原版）
        // 昏厥积累倍率（10A 站点）：cmp r15,0x770 执行前，xmm6（每次攻击的昏厥积累量）× 倍率
        private long _stunGainSite, _stunGainCave, _stunGainMultMem;
        private bool _stunGainHooked;
        private byte[] _stunGainOrig;
        private double _stunGainApplied = 1.0;
        private double _stunGainCached = 1.0;
        // 怪物伤害倍率（NBGFR003 站点）：玩家受到的伤害 × 倍率（CE 表「伤害减免」的代码替代）
        private long _mDmgSite, _mDmgCave, _mDmgMultMem;
        private bool _mDmgHooked;
        private byte[] _mDmgOrig;
        private double _mDmgApplied = 1.0;

        private float ReadFloat(long addr)
        {
            byte[] b = ReadMem(addr, 4);
            return (b == null || b.Length < 4) ? 0f : BitConverter.ToSingle(b, 0);
        }
        private bool WriteFloat(long addr, float v)
        {
            return WriteMem(addr, BitConverter.GetBytes(v));
        }

        private void InitMonsterHooks()
        {
            if (_hp2Site == 0)
            {
                long h = ScanTextForPattern(new byte[] { 0x48, 0x8B, 0x41, 0x10, 0x45, 0x31, 0xC9, 0x48, 0x29, 0xD0, 0x4C, 0x0F, 0x43, 0xC8, 0xB8, 0x01, 0x00, 0x00, 0x00, 0x49, 0x0F, 0x47, 0xC1, 0x45, 0x85, 0xC0, 0x49, 0x0F, 0x44, 0xC1, 0x48, 0x89, 0x41, 0x10, 0xC3 }, 0x1E);
                if (h != 0) { _hp2Site = h; Log("HP2 site resolved"); } else Log("HP2 site not found");
            }
            if (_dmg2Site == 0)
            {
                long d = ScanTextForPattern(new byte[] { 0x48, 0x89, 0x51, 0x18, 0x48, 0x89, 0x51, 0x10, 0xC3 }, 4);
                if (d != 0) { _dmg2Site = d; Log("DMG2 site resolved"); } else Log("DMG2 site not found");
            }
            if (_stunSite == 0)
            {
                byte[] pat = new byte[] { 0xC5, 0xFA, 0x58, 0x86, 0x60, 0x00, 0x00, 0x00, 0xC5, 0xFA, 0x5D, 0x86, 0x64, 0x00, 0x00, 0x00, 0xC5, 0xFA, 0x11, 0x86, 0x60, 0x00, 0x00, 0x00 };
                bool[] mask = new bool[24] { true, true, true, true, true, false, false, false, true, true, true, true, true, false, false, false, true, true, true, true, true, false, false, false };
                long s = ScanTextForPatternMasked(pat, mask, 0);
                if (s != 0) { _stunSite = s; Log("STUN site resolved"); } else Log("STUN site not found");
            }
            if (_odrSite == 0)
            {
                long o = ScanTextForPattern(new byte[] { 0x80, 0x79, 0x50, 0x00, 0x74, 0x13, 0x48, 0x03, 0x51, 0x18 }, 0);
                if (o != 0) { _odrSite = o; Log("ODR site resolved"); } else Log("ODR site not found");
            }
            if (_odrSubSite == 0)
            {
                // 黄条减少函数（vtable 10 号）：cmp [rcx+0x50],0; je +0x12; mov rax,[rcx+0x18]; xor r8d,r8d; sub rax,rdx; cmovae r8,rax; mov [rcx+0x18],r8; ret
                long o2 = ScanTextForPattern(new byte[] { 0x80, 0x79, 0x50, 0x00, 0x74, 0x12, 0x48, 0x8B, 0x41, 0x18, 0x45, 0x31, 0xC0, 0x48, 0x29, 0xD0, 0x4C, 0x0F, 0x43, 0xC0, 0x4C, 0x89, 0x41, 0x18, 0xC3 }, 0);
                if (o2 != 0) { _odrSubSite = o2; Log("ODR_SUB site resolved at 0x" + o2.ToString("X")); } else Log("ODR_SUB site not found");
            }
            if (_stunCdSite == 0)
            {
                // CE 表 10B AOB（CE 的 x 是半字节通配，这里展开成完整字节通配）：
                // C5 xxxxxxxx(7B) 48 8B xxxxxx(5B) 48 8B xxxx(2B) 48 8B xx 48 85 xx 74 xx 48 8B xx FF xxxx(2B) 41 89
                byte[] pat = new byte[] {
                    0xC5, 0,0,0,0,0,0,0,
                    0x48,0x8B, 0,0,0,0,0,
                    0x48,0x8B, 0,0,
                    0x48,0x8B, 0,
                    0x48,0x85, 0,
                    0x74, 0,
                    0x48,0x8B, 0,
                    0xFF, 0,0,
                    0x41,0x89 };
                bool[] mask = new bool[35] {
                    true, false,false,false,false,false,false,false,
                    true,true, false,false,false,false,false,
                    true,true, false,false,
                    true,true, false,
                    true,true, false,
                    true, false,
                    true,true, false,
                    true, false,false,
                    true,true };
                long s = ScanTextForPatternMasked(pat, mask, 0);
                if (s != 0) { _stunCdSite = s; Log("STUN_CD site resolved"); } else Log("STUN_CD site not found");
            }
            if (_stunGainSite == 0)
            {
                // CE 表 10A 站点：cmp r15, 0x770（7 字节，后面跟 4C 89 F9 E8 ...）
                long g = ScanTextForPattern(new byte[] { 0x49, 0x81, 0xC7, 0x70, 0x07, 0x00, 0x00, 0x4C, 0x89, 0xF9, 0xE8 }, 0);
                if (g != 0) { _stunGainSite = g; Log("STUN_GAIN site resolved at 0x" + g.ToString("X")); } else Log("STUN_GAIN site not found");
            }
            if (_mDmgSite == 0)
            {
                // CE 表 NBGFR003：movsxd rdx,[rsi+0xD4]; mov rax,[r14]; mov rcx,r14; call [rax+0x50]; test ebx,ebx
                long d = ScanTextForPattern(new byte[] { 0x48, 0x63, 0x96, 0xD4, 0x00, 0x00, 0x00, 0x49, 0x8B, 0x06, 0x4C, 0x89, 0xF1, 0xFF, 0x50, 0x50, 0x85, 0xDB }, 0);
                if (d != 0) { _mDmgSite = d; Log("M_DMG site resolved at 0x" + d.ToString("X")); } else Log("M_DMG site not found");
            }
        }

        private void ApplyHp2(double mult)
        {
            if (_hp2Site == 0) return;
            if (mult < 0.5) mult = 0.5; if (mult > 5.0) mult = 5.0;
            if (Math.Abs(mult - _hp2Applied) < 0.01) return;
            if (Math.Abs(mult - 1.0) < 0.01)
            {
                if (_hp2Hooked) { WriteMem(_hp2Site, _hp2Orig); _hp2Hooked = false; Log("HP2 restored"); }
                _hp2Applied = mult; return;
            }
            int n = (int)Math.Round(mult * 2);
            if (n < 1) n = 1; if (n > 10) n = 10;
            if (_hp2Cave == 0) { _hp2Cave = AllocNear(_hp2Site, 64); if (_hp2Cave == 0) { Log("HP2 cave alloc failed"); return; } }
            var cave = new System.Collections.Generic.List<byte>();
            cave.AddRange(new byte[] { 0x48, 0x6B, 0xC0, (byte)n });
            cave.AddRange(new byte[] { 0x48, 0xD1, 0xE8 });
            cave.AddRange(new byte[] { 0x48, 0x89, 0x41, 0x10 });
            cave.Add(0xC3);
            Marshal.Copy(cave.ToArray(), 0, (IntPtr)_hp2Cave, cave.Count);
            if (!_hp2Hooked)
            {
                var orig = ReadMem(_hp2Site, 5);
                if (orig == null || orig[0] != 0x48 || orig[1] != 0x89 || orig[2] != 0x41 || orig[3] != 0x10 || orig[4] != 0xC3) { Log("HP2 orig mismatch"); return; }
                _hp2Orig = orig;
                byte[] patch = new byte[5]; patch[0] = 0xE9;
                BitConverter.GetBytes((int)(_hp2Cave - (_hp2Site + 5))).CopyTo(patch, 1);
                if (!WriteMem(_hp2Site, patch)) { Log("HP2 patch failed"); return; }
                var chk = ReadMem(_hp2Site, 5);
                if (chk == null || chk[0] != 0xE9) { Log("HP2 verify failed"); return; }
                _hp2Hooked = true;
            }
            _hp2Applied = mult;
            Log("HP2 applied x" + mult);
        }

        private void ApplyDmg2(double mult)
        {
            if (_dmg2Site == 0) return;
            if (mult < 0.5) mult = 0.5; if (mult > 1000.0) mult = 1000.0;
            if (Math.Abs(mult - _dmg2Applied) < 0.01) return;
            long patchAddr = _dmg2Site - 4; // 函数入口（同时设置 +0x18 和 +0x10）
            if (Math.Abs(mult - 1.0) < 0.01)
            {
                if (_dmg2Hooked) { WriteMem(patchAddr, _dmg2Orig); _dmg2Hooked = false; Log("DMG2 restored"); }
                _dmg2Applied = mult; return;
            }
            int n = (int)Math.Round(mult * 2);
            if (n < 1) n = 1; if (n > 2000) n = 2000;
            if (_dmg2Cave == 0) { _dmg2Cave = AllocNear(_dmg2Site, 64); if (_dmg2Cave == 0) { Log("DMG2 cave alloc failed"); return; } }
            var cave = new System.Collections.Generic.List<byte>();
            cave.AddRange(new byte[] { 0x48, 0x69, 0xD2 });            // imul rdx,rdx,imm32（支持到 1000 倍）
            cave.AddRange(BitConverter.GetBytes(n));
            cave.AddRange(new byte[] { 0x48, 0xD1, 0xEA });            // shr rdx,1
            cave.AddRange(new byte[] { 0x48, 0x89, 0x51, 0x18 });      // mov [rcx+0x18],rdx
            cave.AddRange(new byte[] { 0x48, 0x89, 0x51, 0x10 });      // mov [rcx+0x10],rdx
            cave.Add(0xC3);
            Marshal.Copy(cave.ToArray(), 0, (IntPtr)_dmg2Cave, cave.Count);
            if (!_dmg2Hooked)
            {
                var orig = ReadMem(patchAddr, 5);
                if (orig == null || orig[0] != 0x48 || orig[1] != 0x89 || orig[2] != 0x51 || orig[3] != 0x18 || orig[4] != 0x48) { Log("DMG2 orig mismatch"); return; }
                _dmg2Orig = orig;
                byte[] patch = new byte[5]; patch[0] = 0xE9;
                BitConverter.GetBytes((int)(_dmg2Cave - (patchAddr + 5))).CopyTo(patch, 1);
                if (!WriteMem(patchAddr, patch)) { Log("DMG2 patch failed"); return; }
                var chk = ReadMem(patchAddr, 5);
                if (chk == null || chk[0] != 0xE9) { Log("DMG2 verify failed"); return; }
                _dmg2Hooked = true;
            }
            _dmg2Applied = mult;
            Log("DMG2 applied x" + mult);
        }

        private void ApplyStun(double slotMult)
        {
            if (_stunSite == 0) return;
            // 槽量倍率 = 昏厥条上限倍数（只放大，不缩小）：1 = 原版，2 = 上限翻倍
            if (slotMult < 1.0) slotMult = 1.0;
            if (slotMult > 1000.0) slotMult = 1000.0;
            if (Math.Abs(slotMult - _stunSlotApplied) < 0.01 && _stunHooked) return;   // hook 装一次即可（诊断需要 rsi 指针）
            _stunSlotApplied = slotMult;

            if (false && slotMult <= 1.001 && _stunHooked)   // 诊断版：hook 常驻不卸载
            {
                if (_stunHooked)
                {
                    WriteMem(_stunSite + 8, _stunOrig);
                    _stunHooked = false;
                }
                foreach (var kv in _stunCaps)
                {
                    try { WriteFloat(kv.Key + 0x64, kv.Value.Base); } catch { }
                }
                _stunCaps.Clear();
                Log("STUN restored");
                return;
            }

            // rsi 暂存槽必须和 cave 同页（RIP 相对 ±2GB），否则 mov [rip+disp] 会写出界
            if (_stunCave == 0) { _stunCave = AllocNear(_stunSite + 8, 128); if (_stunCave == 0) { Log("STUN cave alloc failed"); return; } }
            _stunRsiMem = _stunCave + 96;
            try { WriteMem(_stunRsiMem, new byte[8]); } catch { }
            byte[] orig = ReadMem(_stunSite + 8, 8);
            if (orig == null || orig[0] != 0xC5 || orig[1] != 0xFA || orig[2] != 0x5D || orig[3] != 0x86 || orig[4] != 0x64)
            { Log("STUN vminss mismatch: " + (orig == null ? "null" : BitConverter.ToString(orig))); return; }
            if (!_stunHooked)
            {
                _stunOrig = orig;
                var cave = new System.Collections.Generic.List<byte>();
                // mov [rip+disp32], rsi  —— 记录昏厥组件指针
                cave.AddRange(new byte[] { 0x48, 0x89, 0x35, 0, 0, 0, 0 });
                int dispRip = (int)(_stunRsiMem - (_stunCave + 7));
                var dp = BitConverter.GetBytes(dispRip);
                for (int k = 0; k < 4; k++) cave[3 + k] = dp[k];
                // 原 vminss xmm0,xmm0,[rsi+0x64]
                cave.AddRange(orig);
                // jmp back -> _stunSite+16
                cave.Add(0xE9);
                int rel = (int)((_stunSite + 16) - (_stunCave + cave.Count + 4));
                cave.AddRange(BitConverter.GetBytes(rel));
                Marshal.Copy(cave.ToArray(), 0, (IntPtr)_stunCave, cave.Count);
                byte[] patch = new byte[8]; patch[0] = 0xE9;
                BitConverter.GetBytes((int)(_stunCave - (_stunSite + 8 + 5))).CopyTo(patch, 1);
                patch[5] = 0x90; patch[6] = 0x90; patch[7] = 0x90;
                if (!WriteMem(_stunSite + 8, patch)) { Log("STUN patch failed"); return; }
                var chk = ReadMem(_stunSite + 8, 5);
                if (chk == null || chk[0] != 0xE9) { Log("STUN verify failed"); return; }
                _stunHooked = true;
            }
            Log("STUN cap x" + slotMult);
        }

        // 昏厥冷却倍率：hook 10B 站点（vmovss [rbx+0x800],xmm0，xmm0 来自 [rbx+0x7FC]）
        // 把写入值改成 原值 × 倍率；0 = 无冷却，1 = 原版（还原），0~5 缩放
        private void ApplyStunCooldown(double mult)
        {
            if (_stunCdSite == 0) return;
            if (mult < 0.0) mult = 0.0; if (mult > 5.0) mult = 5.0;
            bool isOff = Math.Abs(mult - 1.0) < 0.01;
            if (isOff)
            {
                if (_stunCdHooked)
                {
                    WriteMem(_stunCdSite, _stunCdOrig);
                    _stunCdHooked = false;
                    Log("STUN_CD restored");
                }
                _stunCdApplied = mult;
                return;
            }
            if (_stunCdHooked)
            {
                if (Math.Abs(mult - _stunCdApplied) >= 0.01)
                {
                    WriteFloat(_stunCdMultMem, (float)mult);
                    _stunCdApplied = mult;
                    Log("STUN_CD updated x" + mult);
                }
                return;
            }
            byte[] orig = ReadMem(_stunCdSite, 8);
            if (orig == null || orig.Length < 8) { Log("STUN_CD read fail"); return; }
            // 校验：C5 ?? 11 ?? ?? ?? ?? ??（vmovss [r?+disp32], xmm0）
            if (orig[0] != 0xC5 || orig[2] != 0x11 || (orig[3] & 0xC0) != 0x80)
            {
                Log("STUN_CD orig mismatch: " + BitConverter.ToString(orig));
                return;
            }
            if (_stunCdCave == 0)
            {
                _stunCdCave = AllocNear(_stunCdSite, 128);
                if (_stunCdCave == 0) { Log("STUN_CD cave alloc failed"); return; }
                _stunCdMultMem = _stunCdCave + 64;
            }
            WriteFloat(_stunCdMultMem, (float)mult);
            var cave = new System.Collections.Generic.List<byte>();
            cave.AddRange(new byte[] { 0xC5, 0xFA, 0x59, 0x05 }); // vmulss xmm0,xmm0,[rip+mult]
            int md = (int)(_stunCdMultMem - (_stunCdCave + cave.Count + 4));
            cave.AddRange(BitConverter.GetBytes(md));
            cave.AddRange(orig);                                    // 原 vmovss [r?+disp32],xmm0
            int jmpAt = cave.Count;
            cave.AddRange(new byte[] { 0xE9, 0, 0, 0, 0 });
            int rel = (int)((_stunCdSite + 8) - (_stunCdCave + jmpAt + 5));
            var rb = BitConverter.GetBytes(rel);
            for (int k = 0; k < 4; k++) cave[jmpAt + 1 + k] = rb[k];
            Marshal.Copy(cave.ToArray(), 0, (IntPtr)_stunCdCave, cave.Count);
            _stunCdOrig = orig;
            byte[] patch = new byte[8]; patch[0] = 0xE9;
            BitConverter.GetBytes((int)(_stunCdCave - (_stunCdSite + 5))).CopyTo(patch, 1);
            patch[5] = 0x90; patch[6] = 0x90; patch[7] = 0x90;
            if (!WriteMem(_stunCdSite, patch)) { Log("STUN_CD patch failed"); return; }
            var chk = ReadMem(_stunCdSite, 8);
            if (chk == null || chk[0] != 0xE9) { Log("STUN_CD verify failed"); return; }
            _stunCdHooked = true;
            _stunCdApplied = mult;
            Log("STUN_CD applied x" + mult);
        }

        // 昏厥积累倍率：hook 10A 站点（cmp r15,0x770），执行前把 xmm6（每次攻击的昏厥积累量）× 倍率
        // 替代原「挂 status 134 buff」方案——本地计算，不依赖网络/服务器同步，联机延迟时也稳定
        private void ApplyStunGain(double mult)
        {
            if (_stunGainSite == 0) return;
            if (mult < 0.01) mult = 0.01; if (mult > 5.0) mult = 5.0;
            bool isOff = Math.Abs(mult - 1.0) < 0.01;
            if (isOff)
            {
                if (_stunGainHooked)
                {
                    WriteMem(_stunGainSite, _stunGainOrig);
                    _stunGainHooked = false;
                    Log("STUN_GAIN restored");
                }
                _stunGainApplied = mult;
                return;
            }
            if (_stunGainHooked)
            {
                if (Math.Abs(mult - _stunGainApplied) >= 0.01)
                {
                    WriteFloat(_stunGainMultMem, (float)mult);
                    _stunGainApplied = mult;
                    Log("STUN_GAIN updated x" + mult);
                }
                return;
            }
            byte[] orig = ReadMem(_stunGainSite, 7);
            if (orig == null || orig.Length < 7) { Log("STUN_GAIN read fail"); return; }
            if (orig[0] != 0x49 || orig[1] != 0x81 || orig[2] != 0xC7)
            {
                Log("STUN_GAIN orig mismatch: " + BitConverter.ToString(orig));
                return;
            }
            if (_stunGainCave == 0)
            {
                _stunGainCave = AllocNear(_stunGainSite, 128);
                if (_stunGainCave == 0) { Log("STUN_GAIN cave alloc failed"); return; }
                _stunGainMultMem = _stunGainCave + 64;
            }
            WriteFloat(_stunGainMultMem, (float)mult);
            var cave = new System.Collections.Generic.List<byte>();
            cave.AddRange(new byte[] { 0xF3, 0x0F, 0x59, 0x35 }); // mulss xmm6,[rip+mult]
            int md = (int)(_stunGainMultMem - (_stunGainCave + cave.Count + 4));
            cave.AddRange(BitConverter.GetBytes(md));
            cave.AddRange(orig);                                   // 原 cmp r15,0x770
            int jmpAt = cave.Count;
            cave.AddRange(new byte[] { 0xE9, 0, 0, 0, 0 });
            int rel = (int)((_stunGainSite + 7) - (_stunGainCave + jmpAt + 5));
            var rb = BitConverter.GetBytes(rel);
            for (int k = 0; k < 4; k++) cave[jmpAt + 1 + k] = rb[k];
            Marshal.Copy(cave.ToArray(), 0, (IntPtr)_stunGainCave, cave.Count);
            _stunGainOrig = orig;
            byte[] patch = new byte[7]; patch[0] = 0xE9;
            BitConverter.GetBytes((int)(_stunGainCave - (_stunGainSite + 5))).CopyTo(patch, 1);
            patch[5] = 0x90; patch[6] = 0x90;
            if (!WriteMem(_stunGainSite, patch)) { Log("STUN_GAIN patch failed"); return; }
            var chk = ReadMem(_stunGainSite, 7);
            if (chk == null || chk[0] != 0xE9) { Log("STUN_GAIN verify failed"); return; }
            _stunGainHooked = true;
            _stunGainApplied = mult;
            Log("STUN_GAIN applied x" + mult);
        }

        // 怪物伤害倍率：hook NBGFR003（movsxd rdx,[rsi+0xD4]）
        // [r14+0xAE]==1 是玩家受到的伤害 → rdx × 倍率；其它方向不动
        // 替代原「给敌人挂攻击 UP buff」方案：本地计算，联机延迟时不会挂不上
        private void ApplyMonsterDamage(double mult)
        {
            if (_mDmgSite == 0) return;
            if (mult < 0.1) mult = 0.1; if (mult > 500.0) mult = 500.0;
            bool isOff = Math.Abs(mult - 1.0) < 0.01;
            if (isOff)
            {
                if (_mDmgHooked)
                {
                    WriteMem(_mDmgSite, _mDmgOrig);
                    _mDmgHooked = false;
                    Log("M_DMG restored");
                }
                _mDmgApplied = mult;
                return;
            }
            if (_mDmgHooked)
            {
                if (Math.Abs(mult - _mDmgApplied) >= 0.01)
                {
                    WriteFloat(_mDmgMultMem, (float)mult);
                    _mDmgApplied = mult;
                    Log("M_DMG updated x" + mult);
                }
                return;
            }
            byte[] orig = ReadMem(_mDmgSite, 7);
            if (orig == null || orig.Length < 7 || orig[0] != 0x48 || orig[1] != 0x63)
            {
                Log("M_DMG orig mismatch: " + (orig == null ? "null" : BitConverter.ToString(orig)));
                return;
            }
            if (_mDmgCave == 0)
            {
                _mDmgCave = AllocNear(_mDmgSite, 128);
                if (_mDmgCave == 0) { Log("M_DMG cave alloc failed"); return; }
                _mDmgMultMem = _mDmgCave + 96;
            }
            WriteFloat(_mDmgMultMem, (float)mult);
            var cave = new System.Collections.Generic.List<byte>();
            cave.AddRange(orig);                                                        // movsxd rdx,[rsi+0xD4]
            cave.AddRange(new byte[] { 0x41, 0x80, 0xBE, 0xAE, 0x00, 0x00, 0x00, 0x01 }); // cmp byte [r14+0xAE],1
            cave.AddRange(new byte[] { 0x75, 0x12 });                                   // jne +18（跳到 jmp 回原流程；cvtsi2ss 是 5 字节不是 4）
            cave.AddRange(new byte[] { 0xF3, 0x48, 0x0F, 0x2A, 0xC2 });                 // cvtsi2ss xmm0, rdx
            cave.AddRange(new byte[] { 0xF3, 0x0F, 0x59, 0x05 });                       // mulss xmm0,[rip+mult]
            int md = (int)(_mDmgMultMem - (_mDmgCave + cave.Count + 4));
            cave.AddRange(BitConverter.GetBytes(md));
            cave.AddRange(new byte[] { 0xF3, 0x48, 0x0F, 0x2D, 0xD0 });                 // cvtss2si rdx, xmm0（ModRM=D0：目标 rdx）
            int jmpAt = cave.Count;
            cave.AddRange(new byte[] { 0xE9, 0, 0, 0, 0 });
            int rel = (int)((_mDmgSite + 7) - (_mDmgCave + jmpAt + 5));
            var rb = BitConverter.GetBytes(rel);
            for (int k = 0; k < 4; k++) cave[jmpAt + 1 + k] = rb[k];
            Marshal.Copy(cave.ToArray(), 0, (IntPtr)_mDmgCave, cave.Count);
            _mDmgOrig = orig;
            byte[] patch = new byte[7]; patch[0] = 0xE9;
            BitConverter.GetBytes((int)(_mDmgCave - (_mDmgSite + 5))).CopyTo(patch, 1);
            patch[5] = 0x90; patch[6] = 0x90;
            if (!WriteMem(_mDmgSite, patch)) { Log("M_DMG patch failed"); return; }
            var chk = ReadMem(_mDmgSite, 7);
            if (chk == null || chk[0] != 0xE9) { Log("M_DMG verify failed"); return; }
            _mDmgHooked = true;
            _mDmgApplied = mult;
            Log("M_DMG applied x" + mult);
        }

        // 主线程轮询：把捕获到的昏厥组件的上限乘上槽量倍率（幂等，能跟随游戏重置/递增）
        private void UpdateStunCaps()
        {
            if (_stunRsiMem == 0) return;
            // 注意：不再因为是 1.0 就提前返回——诊断需要每次都能 dump
            long rsi;
            rsi = ReadPtr64(_stunRsiMem);
            if (rsi < 0x10000 || rsi > 0x7FFFFFFFFFFF)
            {
                if (!_stunRsiBadLogged) { _stunRsiBadLogged = true; Log("STUN_RSI_INVALID | rsi=0x" + rsi.ToString("X")); }
                return;
            }
            if (Environment.TickCount64 - _stunDumpAt >= 500) { _stunDumpAt = Environment.TickCount64; DumpStunWindow(rsi); }
            if (!_stunPtrLogged) { _stunPtrLogged = true; var pb = new System.Text.StringBuilder(); for (int q = 0; q < 8; q++) { long v = ReadPtr64(rsi + q * 8); pb.Append("+" + (q * 8).ToString("X2") + "=0x" + v.ToString("X") + " "); } Log("STUN_PTR | rsi=0x" + rsi.ToString("X") + " | " + pb); }
            float cap = ReadFloat(rsi + 0x64);
            float cur = ReadFloat(rsi + 0x60);
            if (!_stunRsiLogged)
            {
                _stunRsiLogged = true;
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < 12; i++)
                {
                    long off = 0x30 + i * 4;
                    sb.Append("+" + off.ToString("X2") + "=" + ReadFloat(rsi + off) + " ");
                }
                Log("STUN_RSI | rsi=0x" + rsi.ToString("X") + " cur=" + cur + " cap=" + cap + " | " + sb);
            }
            if (!(cap > 0.0f) || cap > 1e9f || float.IsNaN(cap) || float.IsInfinity(cap)) return;
            float baseCap, applied;
            if (_stunCaps.TryGetValue(rsi, out var rec))
            {
                baseCap = rec.Base;
                applied = rec.Applied;
                // 游戏把上限重置/递增了（既不是 base 也不是我们写的值）→ 以当前值作为新基准
                if (Math.Abs(cap - baseCap) > 0.001f && Math.Abs(cap - applied) > 0.001f)
                {
                    baseCap = cap;
                    applied = cap;
                }
            }
            else
            {
                baseCap = cap;
                applied = cap;
            }
            float want = (float)(baseCap * _stunSlotApplied);
            if (Math.Abs(cap - want) > 0.001f)
            {
                WriteFloat(rsi + 0x64, want);
                Log("STUN_CAP | rsi=0x" + rsi.ToString("X") + " base=" + baseCap + " -> " + want + " (x" + _stunSlotApplied + ")");
            }
            _stunCaps[rsi] = (baseCap, want);
            if (_stunCaps.Count > 200) _stunCaps.Clear();
        }

        // 诊断：dump 昏厥组件 0x00~0x100 的浮点值（变化时才输出），用于定位「昏厥冷却」字段
        private void DumpStunWindow(long rsi)
        {
            try
            {
                long nowMs = Environment.TickCount64;
                // 只有真的要打日志时才拼字符串（每 500ms 拼一次 1KB+ 的 dump 会白烧 CPU）
                bool wantLog = nowMs - _stunDumpLastLog >= 5000;
                var sb = wantLog ? new System.Text.StringBuilder() : null;
                bool changed = false;
                int okChunks = 0;
                for (int c = 0; c < 8; c++)
                {
                    byte[] buf = ReadMem(rsi + c * 0x80, 0x80);
                    if (buf == null) continue;
                    okChunks++;
                    for (int j = 0; j < 32; j++)
                    {
                        int i = c * 32 + j;
                        float f = BitConverter.ToSingle(buf, j * 4);
                        if (float.IsNaN(f) || float.IsInfinity(f)) { _stunDumpPrev[i] = 0; continue; }
                        if (Math.Abs(f - _stunDumpPrev[i]) > 0.0001f) { changed = true; _stunDumpPrev[i] = f; }
                        if (sb != null && f != 0) sb.Append("+" + (i * 4).ToString("X3") + "=" + f.ToString("0.###") + " ");
                    }
                }
                if (okChunks == 0) { if (!_stunDumpFailLogged) { _stunDumpFailLogged = true; Log("STUN_WIN_FAIL | rsi=0x" + rsi.ToString("X") + " 全部块读取失败"); } return; }
                if (changed && wantLog) { _stunDumpLastLog = nowMs; Log("STUN_WIN | rsi=0x" + rsi.ToString("X") + " chunks=" + okChunks + " | " + sb); }
            }
            catch { }
        }

        private void ApplyOdRate(double odMult, double brkMult)
        {
            if (_odrSite == 0) return;
            // 2026-11-23 重写：黄条增量（rdx）按方向分别乘倍率。
            //   黄条向右增加（delta > 0）→ OD 减伤进度倍率（odMult）
            //   黄条向左减少（delta < 0）→ 破防进度倍率（brkMult）
            // 原函数：value += delta; value = max(value, -1)（rdx=delta，[rcx+0x18]=当前黄条值）。
            // 不再判断状态（旧的 [rsi+0x1910] 用错寄存器是崩溃根源），不碰 xmm0。
            if (odMult < 0.1) odMult = 0.1; if (odMult > 20.0) odMult = 20.0;
            if (brkMult < 0.1) brkMult = 0.1; if (brkMult > 20.0) brkMult = 20.0;
            int nOd = (int)Math.Round(odMult * 16); if (nOd < 1) nOd = 1; if (nOd > 320) nOd = 320;
            // 破防倍率语义：数值越大 → 黄条掉得越慢（破防越难）；内部取反比例（2 → 慢一倍，0.5 → 快两倍）
            int nBrk = (int)Math.Round(16.0 / brkMult); if (nBrk < 1) nBrk = 1; if (nBrk > 320) nBrk = 320;
            // 精度 1/16：内存里存的是 "倍率×16"，cave 里 imul 后 sar 4
            // 注意：即使倍率 = 1.0 也**不还原 cave**。
            // cave 是唯一记录「黄条对象指针（+32）」的地方，HUD 靠它读黄条当前值 = [rcx+0x18]。
            // 倍率 1.0 时 nOd/nBrk = 16（×16 精度 → ÷16 后原值），行为与原版一致，只是多一次 imul。
            if (_odrHooked)
            {
                // 诊断：正/负向路径计数（黄条涨/掉是否真的走这个函数）
                try
                {
                    var posB = ReadMem(_odrMultMem + 24, 4);
                    var negB = ReadMem(_odrMultMem + 16, 4);
                    if (posB != null && negB != null)
                    {
                        int pos = BitConverter.ToInt32(posB, 0), neg = BitConverter.ToInt32(negB, 0);
                        if ((pos != _odrPosSeen || neg != _odrNegSeen) && Environment.TickCount64 - _odrCntLastLog >= 5000)
                        {
                            _odrPosSeen = pos; _odrNegSeen = neg;
                            _odrCntLastLog = Environment.TickCount64;
                            Log("ODR_CNT | 正向(黄条增)=" + pos + " 负向(黄条减)=" + neg);
                        }
                    }
                }
                catch { }
                // 诊断：黄条对象地址 → 武装写断点（找黄条减少的写入入口）
                try
                {
                    var rcxB = ReadMem(_odrMultMem + 32, 8);
                    long rcx = rcxB == null ? -1 : BitConverter.ToInt64(rcxB, 0);
                    if (rcx != _hpBarLastRcx)
                    {
                        _hpBarLastRcx = rcx;
                        Log("ODR_DIAG | lastRcx=" + (rcx < 0 ? "readfail" : "0x" + rcx.ToString("X")) + " cave=0x" + _odrCave.ToString("X"));
                    }
                    // 2026-11-23 回退：写断点每帧触发 + VEH 设置上下文，开销过大导致游戏闪退，暂停使用
                    // if (rcx > 0) HpBarWatchArm(rcx + 0x18);
                }
                catch (Exception ex) { Log("ODR_DIAG ex: " + ex.Message); }
                // 诊断：黄条对象 vtable（用于静态定位"减少"方法；轻量，不设断点）
                try
                {
                    var vtB = ReadMem(_odrMultMem + 40, 8);
                    if (vtB != null)
                    {
                        long vt = BitConverter.ToInt64(vtB, 0);
                        if (vt > 0 && vt != _odrVtSeen)
                        {
                            _odrVtSeen = vt;
                            var sb = new System.Text.StringBuilder();
                            var arrB = ReadMem(vt, 64 * 8);
                            if (arrB != null)
                            {
                                for (int k = 0; k < 64; k++)
                                {
                                    long fp = BitConverter.ToInt64(arrB, k * 8);
                                    long frva = fp - _base;
                                    if (frva > 0 && frva < 0x10000000) sb.Append(" " + k + ":0x" + frva.ToString("X"));
                                }
                            }
                            Log("ODR_VT | vt=0x" + vt.ToString("X") + " |" + sb);
                        }
                    }
                }
                catch { }
                // 诊断：黄条减少函数调用计数（判断 OD 状态黄条减少是否真的走这个函数）
                if (_odrSubHooked)
                {
                    try
                    {
                        var csB = ReadMem(_odrSubMultMem + 8, 4);
                        if (csB != null)
                        {
                            int cs = BitConverter.ToInt32(csB, 0);
                            if (cs != _odrSubSeen) { _odrSubSeen = cs; Log("ODR_SUB_CNT | 黄条减少函数累计调用 " + cs + " 次"); }
                        }
                    }
                    catch { }
                }
                // 诊断：黄条增加函数的调用者（找上层"伤害→OD 值"逻辑，里面可能有减少分支）
                try
                {
                    var clB = ReadMem(_odrMultMem + 48, 8);
                    if (clB != null)
                    {
                        long cl = BitConverter.ToInt64(clB, 0);
                        if (cl > 0 && cl != _odrCallerSeen)
                        {
                            _odrCallerSeen = cl;
                            long clRva = cl - _base;
                            Log("ODR_CALLER | caller=0x" + cl.ToString("X") + " rva=0x" + clRva.ToString("X"));
                        }
                    }
                }
                catch { }
                if (Math.Abs(odMult - _odrApplied) < 0.01 && Math.Abs(brkMult - _brkApplied) < 0.01) return;
                WriteMem(_odrMultMem, BitConverter.GetBytes((long)nOd));
                WriteMem(_odrMultMem + 8, BitConverter.GetBytes((long)nBrk));
                if (_odrSubHooked) WriteMem(_odrSubMultMem, BitConverter.GetBytes((long)nBrk));
                _odrApplied = odMult; _brkApplied = brkMult;
                Log("ODR(黄条倍率) updated OD x" + odMult + " 破防 x" + brkMult);
                return;
            }
            byte[] orig = ReadMem(_odrSite + 6, 11);
            if (orig == null || orig.Length < 11 || orig[0] != 0x48 || orig[1] != 0x03)
            {
                Log("ODR orig mismatch: " + (orig == null ? "null" : BitConverter.ToString(orig)));
                return;
            }
            if (_odrCave == 0)
            {
                _odrCave = AllocNear(_odrSite + 6, 192);
                if (_odrCave == 0) { Log("ODR cave alloc failed"); return; }
                _odrMultMem = _odrCave + 96;
            }
            WriteMem(_odrMultMem, BitConverter.GetBytes((long)nOd));
            WriteMem(_odrMultMem + 8, BitConverter.GetBytes((long)nBrk));
            var cave = new System.Collections.Generic.List<byte>();
            cave.AddRange(new byte[] { 0x48, 0x85, 0xD2 });           // test rdx,rdx（黄条增量正负）（0-2）
            cave.AddRange(new byte[] { 0x78, 0x15 });                 // js 负向（+21 → 26，破防）（3-4）
            cave.AddRange(new byte[] { 0x48, 0x0F, 0xAF, 0x15 });     // 正向：imul rdx,[rip+OD倍率]（5-12）
            cave.AddRange(BitConverter.GetBytes((int)(_odrMultMem - (_odrCave + cave.Count + 4))));
            cave.AddRange(new byte[] { 0x48, 0xC1, 0xFA, 0x04 });     // sar rdx,4（÷16）（13-17）
            cave.AddRange(new byte[] { 0xFF, 0x05 });                 // inc dword [rip+正向计数]（18-23）
            cave.AddRange(BitConverter.GetBytes((int)(_odrMultMem + 24 - (_odrCave + cave.Count + 4))));
            cave.AddRange(new byte[] { 0xEB, 0x13 });                 // jmp apply（+19 → 45）（24-25）
            cave.AddRange(new byte[] { 0xFF, 0x05 });                 // 负向：inc dword [rip+负向计数]（26-31）
            cave.AddRange(BitConverter.GetBytes((int)(_odrMultMem + 16 - (_odrCave + cave.Count + 4))));
            cave.AddRange(new byte[] { 0x48, 0x0F, 0xAF, 0x15 });     // imul rdx,[rip+破防倍率]（32-39）
            cave.AddRange(BitConverter.GetBytes((int)(_odrMultMem + 8 - (_odrCave + cave.Count + 4))));
            cave.AddRange(new byte[] { 0x48, 0xC1, 0xFA, 0x04 });     // sar rdx,4（÷16）（40-44）
            cave.AddRange(orig);                                       // 原 11 字节（add rdx,[rcx+0x18] + mov rax,-1）（45-55）
            cave.AddRange(new byte[] { 0x48, 0x89, 0x0D });           // mov [rip+lastRcx], rcx（56-62，诊断用）
            cave.AddRange(BitConverter.GetBytes((int)(_odrMultMem + 32 - (_odrCave + cave.Count + 4))));
            cave.AddRange(new byte[] { 0x4C, 0x8B, 0x01 });           // mov r8,[rcx]（黄条对象 vtable，63-65）
            cave.AddRange(new byte[] { 0x4C, 0x89, 0x05 });           // mov [rip+vt], r8（66-72）
            cave.AddRange(BitConverter.GetBytes((int)(_odrMultMem + 40 - (_odrCave + cave.Count + 4))));
            cave.AddRange(new byte[] { 0x4C, 0x8B, 0x0C, 0x24 });     // mov r9,[rsp]（返回地址 = 调用者，73-76）
            cave.AddRange(new byte[] { 0x4C, 0x89, 0x0D });           // mov [rip+caller], r9（77-83）
            cave.AddRange(BitConverter.GetBytes((int)(_odrMultMem + 48 - (_odrCave + cave.Count + 4))));
            int jmpAt = cave.Count;
            cave.AddRange(new byte[] { 0xE9, 0, 0, 0, 0 });
            int rel = (int)((_odrSite + 17) - (_odrCave + jmpAt + 5)); // 回到 cmovae
            var rb = BitConverter.GetBytes(rel); for (int k = 0; k < 4; k++) cave[jmpAt + 1 + k] = rb[k];
            Marshal.Copy(cave.ToArray(), 0, (IntPtr)_odrCave, cave.Count);
            _odrOrig = orig;
            byte[] patch = new byte[5]; patch[0] = 0xE9;
            BitConverter.GetBytes((int)(_odrCave - (_odrSite + 6 + 5))).CopyTo(patch, 1);
            if (!WriteMem(_odrSite + 6, patch)) { Log("ODR patch failed"); return; }
            var chk = ReadMem(_odrSite + 6, 5);
            if (chk == null || chk[0] != 0xE9) { Log("ODR verify failed"); return; }
            _odrHooked = true;
            _odrApplied = odMult; _brkApplied = brkMult;
            Log("ODR(黄条倍率) applied OD x" + odMult + " 破防 x" + brkMult);
            // 黄条减少（破防）cave：patch 0x22C7610+6（mov rax,[rcx+0x18]），先把 rdx（减少量）× 破防倍率，再跳回 sub rax,rdx
            if (_odrSubSite != 0 && !_odrSubHooked)
            {
                byte[] origSub = ReadMem(_odrSubSite + 6, 5);
                if (origSub != null && origSub.Length == 5 && origSub[0] == 0x48 && origSub[1] == 0x8B)
                {
                    if (_odrSubCave == 0)
                    {
                        _odrSubCave = AllocNear(_odrSubSite + 6, 128);
                        if (_odrSubCave != 0) _odrSubMultMem = _odrSubCave + 96;
                    }
                    if (_odrSubCave != 0)
                    {
                        WriteMem(_odrSubMultMem, BitConverter.GetBytes((long)nBrk));
                        var cave2 = new System.Collections.Generic.List<byte>();
                        cave2.AddRange(new byte[] { 0xFF, 0x05 });                 // inc dword [rip+计数]（诊断：减少函数被调用次数）
                        cave2.AddRange(BitConverter.GetBytes((int)(_odrSubMultMem + 8 - (_odrSubCave + cave2.Count + 4))));
                        cave2.AddRange(new byte[] { 0x48, 0x0F, 0xAF, 0x15 });     // imul rdx,[rip+破防倍率]
                        cave2.AddRange(BitConverter.GetBytes((int)(_odrSubMultMem - (_odrSubCave + cave2.Count + 4))));
                        cave2.AddRange(new byte[] { 0x48, 0xC1, 0xFA, 0x04 });     // sar rdx,4（÷16）
                        cave2.AddRange(new byte[] { 0x48, 0x8B, 0x41, 0x18 });     // mov rax,[rcx+0x18]（原指令）
                        cave2.AddRange(new byte[] { 0x45, 0x31, 0xC0 });          // xor r8d,r8d（补被覆盖的）
                        int jmpAt2 = cave2.Count;
                        cave2.AddRange(new byte[] { 0xE9, 0, 0, 0, 0 });
                        int rel2 = (int)((_odrSubSite + 13) - (_odrSubCave + jmpAt2 + 5)); // 到 sub rax,rdx
                        var rb2 = BitConverter.GetBytes(rel2); for (int k = 0; k < 4; k++) cave2[jmpAt2 + 1 + k] = rb2[k];
                        Marshal.Copy(cave2.ToArray(), 0, (IntPtr)_odrSubCave, cave2.Count);
                        _odrSubOrig = origSub;
                        byte[] patch2 = new byte[5]; patch2[0] = 0xE9;
                        BitConverter.GetBytes((int)(_odrSubCave - (_odrSubSite + 6 + 5))).CopyTo(patch2, 1);
                        if (WriteMem(_odrSubSite + 6, patch2))
                        {
                            var chk2 = ReadMem(_odrSubSite + 6, 5);
                            if (chk2 != null && chk2[0] == 0xE9) { _odrSubHooked = true; Log("ODR_SUB(黄条减少) hooked"); }
                        }
                    }
                }
                else Log("ODR_SUB orig mismatch");
            }
        }

        // ══════════ experimental: allow private match for quick quests ══════════
        // IsRandomMatching::Evaluate (2.0.6) at RVA 0x1D4F450, prologue: 56 48 83 EC 60 48 8B 05
        // Force return false -> UI should not lock the match type to "random".
        private void InitMatchTypeBypass()
        {
            try
            {
                long addr = _base + 0x1D4F450;
                byte[] orig = new byte[7];
                if (!ReadProcessMemory(_process, (IntPtr)addr, orig, 7, out int r) || r != 7)
                {
                    Log("MT: read failed");
                    return;
                }
                if (orig[0] != 0x56 || orig[1] != 0x48 || orig[2] != 0x83 || orig[3] != 0xEC || orig[4] != 0x60)
                {
                    Log("MT: original bytes mismatch, skip");
                    return;
                }
                byte[] patch = new byte[] { 0x31, 0xC0, 0xC3 }; // xor eax,eax ; ret
                if (WriteMem(addr, patch)) Log("MT: IsRandomMatching forced false (experimental)");
                else Log("MT: patch failed");
            }
            catch (Exception ex) { Log("MT exception: " + ex.Message); }
        }

        // ── diagnostic: scan private memory for a dword (used to find lobby/packet structs) ──
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public UIntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }
        [DllImport("kernel32.dll")]
        private static extern int VirtualQuery(IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, IntPtr dwLength);

        private bool _resolvedScanned;
        private bool _f9Down;
        private bool _f10Down;
        private bool _f11Down;

        private string HexAround(byte[] buf, int idx, int lenBestEffort)
        {
            try
            {
                int s = Math.Max(0, idx - 16);
                var sb = new System.Text.StringBuilder();
                for (int k = s; k < idx + 20 && k < lenBestEffort; k++)
                {
                    if (k == idx) sb.Append(" || ");
                    sb.Append(buf[k].ToString("X2") + " ");
                }
                return sb.ToString();
            }
            catch { return ""; }
        }

        private void DebugScanDword(uint value, string tag)
        {
            try
            {
                int hits = 0;
                long addr = 0x10000;
                const long maxAddr = 0x7FFFFFFEFFFF;
                while (addr < maxAddr && hits < 25)
                {
                    MEMORY_BASIC_INFORMATION mbi;
                    if (VirtualQuery((IntPtr)addr, out mbi, (IntPtr)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION))) == 0) break;
                    long baseAddr = mbi.BaseAddress.ToInt64();
                    long size = (long)mbi.RegionSize.ToUInt64();
                    if (size <= 0) break;
                    if (mbi.State == MEM_COMMIT && mbi.Type == 0x20000 && (mbi.Protect == 0x04 || mbi.Protect == 0x08 || mbi.Protect == 0x40 || mbi.Protect == 0x80 || mbi.Protect == 0x20))
                    {
                        for (long off = 0; off < size && hits < 25; off += 0x100000)
                        {
                            int len = (int)Math.Min(0x100000, size - off);
                            byte[] buf = new byte[len];
                            if (!ReadProcessMemory(_process, (IntPtr)(baseAddr + off), buf, len, out int r) || r <= 0) continue;
                            for (int i = 0; i + 4 <= r; i += 4)
                            {
                                if (BitConverter.ToUInt32(buf, i) == value)
                                {
                                    long hitAddr = baseAddr + off + i;
                                    hits++;
                                    Log("SCAN " + tag + " hit 0x" + hitAddr.ToString("X") + " ctx: " + HexAround(buf, i, r));
                                    if (hits >= 25) break;
                                }
                            }
                        }
                    }
                    long next = baseAddr + size;
                    if (next <= addr) break;
                    addr = next;
                }
                Log("SCAN " + tag + " done hits=" + hits);
            }
            catch (Exception ex) { Log("SCAN exception: " + ex.Message); }
        }

        // ══════════ diagnostic: hook CreateLobby UI action (RVA 0x1BD3020) ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void LobbyActionFn(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4);
        private IHook<LobbyActionFn> _lobbyActionHook;
        private long _lobbyActionRva = 0x1BD3020;
        private bool _lobbyHooked;
        private volatile bool _diagLobby, _diagChgMatch, _diagSetMatchMode, _diagWrapSend, _diagVeh;
        private volatile bool _forceHost;
        private volatile bool _noLinkBroadcast;
        private volatile bool _tutorialSeg; // 新手/普通段（401-403）：有昏厥教学流程，不上昏厥 buff

        private void DumpMem(string tag, IntPtr addr, int len)
        {
            if (addr == IntPtr.Zero) { Log("DUMP " + tag + " null"); return; }
            try
            {
                byte[] b = new byte[len];
                if (!ReadProcessMemory(_process, addr, b, len, out int r) || r <= 0) { Log("DUMP " + tag + " read failed"); return; }
                for (int i = 0; i < len; i += 16)
                {
                    var sb = new System.Text.StringBuilder();
                    sb.Append("DUMP " + tag + "+0x" + i.ToString("X") + ": ");
                    for (int j = 0; j < 16 && i + j < len; j++) sb.Append(b[i + j].ToString("X2") + " ");
                    Log(sb.ToString());
                }
            }
            catch { }
        }

        private void ScanQuestIdsNear(string tag, IntPtr addr, int len)
        {
            if (addr == IntPtr.Zero) return;
            try
            {
                byte[] b = new byte[len];
                if (!ReadProcessMemory(_process, addr, b, len, out int r) || r <= 0) return;
                for (int i = 0; i + 4 <= r; i += 4)
                {
                    uint v = BitConverter.ToUInt32(b, i);
                    if (v >= 0x00400000u && v <= 0x00500000u)
                        Log("QID " + tag + "+0x" + i.ToString("X") + " = 0x" + v.ToString("X8"));
                }
            }
            catch { }
        }

        private void OnLobbyAction(IntPtr a1, IntPtr a2, IntPtr a3, IntPtr a4)
        {
            if (!_diagLobby) { try { _lobbyActionHook.OriginalFunction(a1, a2, a3, a4); } catch { } return; }
            try
            {
                Log("LOBBY_ACTION a1=0x" + ((long)a1).ToString("X") + " a2=0x" + ((long)a2).ToString("X") + " a3=0x" + ((long)a3).ToString("X") + " a4=0x" + ((long)a4).ToString("X"));
                DumpMem("a1", a1, 0x100);
                if (a2 != IntPtr.Zero) DumpMem("a2", a2, 0x80);
                ScanQuestIdsNear("a1", a1, 0x400);
            }
            catch { }
            try { _lobbyActionHook.OriginalFunction(a1, a2, a3, a4); } catch { }
        }

        private void InitLobbyHook()
        {
            if (_lobbyHooked) return;
            try
            {
                byte[] sig = new byte[10];
                if (!ReadProcessMemory(_process, (IntPtr)(_base + _lobbyActionRva), sig, 10, out int r) || r != 10)
                {
                    Log("lobby action: read failed");
                    return;
                }
                if (sig[0] != 0x55 || sig[1] != 0x56 || sig[2] != 0x57 || sig[3] != 0x48 || sig[4] != 0x81 || sig[5] != 0xEC)
                {
                    Log("lobby action: sig mismatch, skip");
                    return;
                }
                _lobbyActionHook = _hooks.CreateHook<LobbyActionFn>(OnLobbyAction, _base + _lobbyActionRva);
                _lobbyActionHook.Activate();
                _lobbyHooked = true;
                Log("lobby action hook activated at RVA 0x" + _lobbyActionRva.ToString("X"));
            }
            catch (Exception ex) { Log("lobby action hook failed: " + ex.Message); }
        }

        // ══════════ experimental: force lobby max members to 2 (PlayFab) ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int PFCreateLobbyFn(IntPtr stateHandle, IntPtr creator, IntPtr createConfig, IntPtr asyncContext);
        private IHook<PFCreateLobbyFn> _pfLobbyHook;

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        private void InitPfLobbyHook()
        {
            try
            {
                if (_hooks == null) { Log("PF: no hooks interface"); return; }
                IntPtr mod = GetModuleHandle("PlayFabMultiplayerWin.dll");
                if (mod == IntPtr.Zero) { Log("PF: dll not loaded"); return; }
                IntPtr fn = GetProcAddress(mod, "PFMultiplayerCreateAndJoinLobby");
                if (fn == IntPtr.Zero) { Log("PF: export not found"); return; }
                _pfLobbyHook = _hooks.CreateHook<PFCreateLobbyFn>(OnPfCreateLobby, (long)fn);
                _pfLobbyHook.Activate();
                Log("PF lobby hook activated at 0x" + ((long)fn).ToString("X"));
            }
            catch (Exception ex) { Log("PF hook failed: " + ex.Message); }
        }

        private int OnPfCreateLobby(IntPtr stateHandle, IntPtr creator, IntPtr createConfig, IntPtr asyncContext)
        {
            try
            {
                if (createConfig != IntPtr.Zero)
                {
                    byte[] b = new byte[32];
                    if (ReadProcessMemory(_process, createConfig, b, 32, out int r) && r == 32)
                    {
                        uint max = BitConverter.ToUInt32(b, 0);
                        Log("PF lobby create: max=" + max + " cfg: " + BitConverter.ToString(b));
                        if (max > 2)
                        {
                            byte[] nb = BitConverter.GetBytes(2u);
                            if (WriteMem(createConfig.ToInt64(), nb)) Log("PF lobby max forced to 2");
                            else Log("PF lobby max write failed");
                        }
                    }
                }
            }
            catch { }
            try { return _pfLobbyHook.OriginalFunction(stateHandle, creator, createConfig, asyncContext); }
            catch { return -1; }
        }

        // ══════════ diagnostic: hook ChangeGameMatchParam action (RVA 0x1C61580) ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate long ChgMatchFn(IntPtr thisPtr, long arg2, IntPtr arg3, IntPtr arg4);
        private IHook<ChgMatchFn> _chgMatchHook;
        private long _chgMatchRva = 0x1C61580;

        private void InitChgMatchHook()
        {
            try
            {
                if (_hooks == null) { Log("CHG_MATCH: no hooks"); return; }
                long addr = _base + _chgMatchRva;
                byte[] sig = new byte[10];
                if (!ReadProcessMemory(_process, (IntPtr)addr, sig, 10, out int r) || r != 10) { Log("CHG_MATCH: read failed"); return; }
                if (sig[0] != 0x56 || sig[1] != 0x57 || sig[2] != 0x48 || sig[3] != 0x83 || sig[4] != 0xEC) { Log("CHG_MATCH: sig mismatch"); return; }
                _chgMatchHook = _hooks.CreateHook<ChgMatchFn>(OnChgMatch, addr);
                _chgMatchHook.Activate();
                Log("CHG_MATCH hook activated at 0x" + addr.ToString("X"));
            }
            catch (Exception ex) { Log("CHG_MATCH hook failed: " + ex.Message); }
        }

        private long OnChgMatch(IntPtr thisPtr, long arg2, IntPtr arg3, IntPtr arg4)
        {
            if (!_diagChgMatch) { try { return _chgMatchHook.OriginalFunction(thisPtr, arg2, arg3, arg4); } catch { return 0; } }
            try
            {
                Log("CHG_MATCH this=0x" + ((long)thisPtr).ToString("X") + " arg2=0x" + arg2.ToString("X") + " (" + arg2 + ") arg3=0x" + ((long)arg3).ToString("X") + " arg4=0x" + ((long)arg4).ToString("X"));
                DumpMem("chg", thisPtr, 0x120);
                if (thisPtr != IntPtr.Zero)
                {
                    byte[] p = new byte[8];
                    if (ReadProcessMemory(_process, (IntPtr)((long)thisPtr + 0xA0), p, 8, out int r) && r == 8)
                    {
                        long ptr = BitConverter.ToInt64(p, 0);
                        Log("CHG_MATCH +0xA0 = 0x" + ptr.ToString("X"));
                        if (ptr > 0x10000 && ptr < 0x7FFFFFFFFFFF) DumpMem("chg+A0", (IntPtr)ptr, 0x80);
                    }
                }
            }
            catch { }
            try { return _chgMatchHook.OriginalFunction(thisPtr, arg2, arg3, arg4); }
            catch { return 0; }
        }

        // ── diagnostic: scan memory for UTF-8 string, dump context ──
        private void DebugScanString(byte[] needle, string tag, int dumpBefore, int dumpAfter)
        {
            try
            {
                int hits = 0;
                long addr = 0x10000;
                const long maxAddr = 0x7FFFFFFEFFFF;
                while (addr < maxAddr && hits < 8)
                {
                    MEMORY_BASIC_INFORMATION mbi;
                    if (VirtualQuery((IntPtr)addr, out mbi, (IntPtr)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION))) == 0) break;
                    long baseAddr = mbi.BaseAddress.ToInt64();
                    long size = (long)mbi.RegionSize.ToUInt64();
                    if (size <= 0) break;
                    if (mbi.State == MEM_COMMIT && mbi.Type == 0x20000 && (mbi.Protect == 0x04 || mbi.Protect == 0x08 || mbi.Protect == 0x40 || mbi.Protect == 0x80 || mbi.Protect == 0x20))
                    {
                        for (long off = 0; off < size && hits < 8; off += 0x100000)
                        {
                            int len = (int)Math.Min(0x100000, size - off);
                            byte[] buf = new byte[len];
                            if (!ReadProcessMemory(_process, (IntPtr)(baseAddr + off), buf, len, out int r) || r <= 0) continue;
                            int idx = 0;
                            while ((idx = IndexOfBytes(buf, needle, idx)) >= 0 && hits < 8)
                            {
                                long hitAddr = baseAddr + off + idx;
                                hits++;
                                Log("STRSCAN " + tag + " hit 0x" + hitAddr.ToString("X"));
                                // dump around
                                int dumpStart = Math.Max(0, (int)(hitAddr - baseAddr - off) - dumpBefore);
                                int dumpLen = Math.Min(buf.Length - dumpStart, dumpBefore + (int)needle.Length + dumpAfter);
                                if (dumpStart >= 0 && dumpLen > 0) LogHex(tag, buf, dumpStart, dumpLen);
                                idx += 1;
                            }
                        }
                    }
                    long next = baseAddr + size;
                    if (next <= addr) break;
                    addr = next;
                }
                Log("STRSCAN " + tag + " done hits=" + hits);
            }
            catch (Exception ex) { Log("STRSCAN exception: " + ex.Message); }
        }

        private static int IndexOfBytes(byte[] hay, byte[] needle, int start)
        {
            for (int i = start; i <= hay.Length - needle.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++) { if (hay[i + j] != needle[j]) { ok = false; break; } }
                if (ok) return i;
            }
            return -1;
        }

        private void LogHex(string tag, byte[] buf, int start, int len)
        {
            for (int i = start; i < start + len; i += 32)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("HEX " + tag + "+0x" + i.ToString("X") + ": ");
                for (int j = 0; j < 32 && i + j < start + len; j++) sb.Append(buf[i + j].ToString("X2") + " ");
                Log(sb.ToString());
            }
        }

        // ── diagnostic: replace all occurrences of a UTF-8 string in private memory ──
        private int DebugReplaceString(byte[] needle, byte[] replacement, string tag)
        {
            int total = 0;
            try
            {
                long addr = 0x10000;
                const long maxAddr = 0x7FFFFFFEFFFF;
                while (addr < maxAddr)
                {
                    MEMORY_BASIC_INFORMATION mbi;
                    if (VirtualQuery((IntPtr)addr, out mbi, (IntPtr)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION))) == 0) break;
                    long baseAddr = mbi.BaseAddress.ToInt64();
                    long size = (long)mbi.RegionSize.ToUInt64();
                    if (size <= 0) break;
                    if (mbi.State == MEM_COMMIT && mbi.Type == 0x20000 && (mbi.Protect == 0x04 || mbi.Protect == 0x08 || mbi.Protect == 0x40 || mbi.Protect == 0x80))
                    {
                        for (long off = 0; off < size; off += 0x100000)
                        {
                            int len = (int)Math.Min(0x100000, size - off);
                            byte[] buf = new byte[len];
                            if (!ReadProcessMemory(_process, (IntPtr)(baseAddr + off), buf, len, out int r) || r <= 0) continue;
                            int idx = 0; int changed = 0;
                            while ((idx = IndexOfBytes(buf, needle, idx)) >= 0)
                            {
                                long hitAddr = baseAddr + off + idx;
                                uint oldProt2;
                                VirtualProtect((IntPtr)hitAddr, (UIntPtr)(uint)replacement.Length, PAGE_EXECUTE_READWRITE, out oldProt2);
                                if (WriteProcessMemory(_process, (IntPtr)hitAddr, replacement, replacement.Length, out int w2) && w2 == replacement.Length)
                                {
                                    total++; changed++;
                                    Log("REPLACE " + tag + " hit 0x" + hitAddr.ToString("X"));
                                    for (int k = 0; k < replacement.Length; k++) buf[idx + k] = replacement[k];
                                }
                                VirtualProtect((IntPtr)hitAddr, (UIntPtr)(uint)replacement.Length, oldProt2, out _);
                                idx += replacement.Length;
                            }
                        }
                    }
                    long next = baseAddr + size;
                    if (next <= addr) break;
                    addr = next;
                }
                Log("REPLACE " + tag + " total=" + total);
            }
            catch (Exception ex) { Log("REPLACE exception: " + ex.Message); }
            return total;
        }

        // ══════════ diagnostic: hook SetGameMatchUiMode execute (RVA 0x1C60800) ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void SetModeFn(IntPtr thisPtr, IntPtr a2, IntPtr a3, IntPtr a4);
        private IHook<SetModeFn> _setModeHook;
        private long _setModeRva = 0x1C60800;

        private void InitSetModeHook()
        {
            try
            {
                if (_hooks == null) { Log("SET_MATCH_MODE: no hooks"); return; }
                long addr = _base + _setModeRva;
                byte[] sig = new byte[7];
                if (!ReadProcessMemory(_process, (IntPtr)addr, sig, 7, out int r) || r != 7) { Log("SET_MATCH_MODE: read failed"); return; }
                if (sig[0] != 0x48 || sig[1] != 0x8B || sig[2] != 0x05) { Log("SET_MATCH_MODE: sig mismatch"); return; }
                _setModeHook = _hooks.CreateHook<SetModeFn>(OnSetMode, addr);
                _setModeHook.Activate();
                Log("SET_MATCH_MODE hook activated at 0x" + addr.ToString("X"));
            }
            catch (Exception ex) { Log("SET_MATCH_MODE hook failed: " + ex.Message); }
        }

        private void OnSetMode(IntPtr thisPtr, IntPtr a2, IntPtr a3, IntPtr a4)
        {
            if (!_diagSetMatchMode) { try { _setModeHook.OriginalFunction(thisPtr, a2, a3, a4); } catch { } return; }
            try
            {
                int mode = -999;
                byte[] b4 = new byte[4];
                if (thisPtr != IntPtr.Zero && ReadProcessMemory(_process, (IntPtr)((long)thisPtr + 0x38), b4, 4, out int r1) && r1 == 4)
                    mode = BitConverter.ToInt32(b4, 0);
                Log("SET_MATCH_MODE this=0x" + ((long)thisPtr).ToString("X") + " mode=" + mode);
            }
            catch { }
            try { _setModeHook.OriginalFunction(thisPtr, a2, a3, a4); } catch { }
        }
        // ══════════ diagnostic: hardware write watchpoint on the quest slot ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int VehDelegate(IntPtr exceptionInfo);
        private static VehDelegate _vehKeepAlive;
        private static IntPtr _vehHandle;
        private static Mod _inst;
        private volatile bool _watchArmed;
        private IntPtr _watchAddr;
        private long _watchHitRip;
        private int _watchHitFlag;
        private long _watchRearmAt;
        private bool _f12Down;
        private long _watchAutoOffAt;

        [DllImport("kernel32.dll")] private static extern IntPtr AddVectoredExceptionHandler(uint first, VehDelegate handler);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
        [DllImport("kernel32.dll")] private static extern int SuspendThread(IntPtr h);
        [DllImport("kernel32.dll")] private static extern int ResumeThread(IntPtr h);
        [DllImport("kernel32.dll")] private static extern bool GetThreadContext(IntPtr h, IntPtr ctx);
        [DllImport("kernel32.dll")] private static extern bool SetThreadContext(IntPtr h, IntPtr ctx);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();

        private const uint THREAD_SUSPEND_RESUME = 0x0002;
        private const uint THREAD_GET_CONTEXT = 0x0008;
        private const uint THREAD_SET_CONTEXT = 0x0010;
        private const int CONTEXT_FLAGS_OFF = 0x30;
        private const int CONTEXT_DR0 = 0x48;
        private const int CONTEXT_DR7 = 0x70;
        private const int CONTEXT_RIP = 0xF8;
        private const int CONTEXT_SIZE = 0x4D0;

        private static int OnVeh(IntPtr info)
        {
            try
            {
                IntPtr rec = Marshal.ReadIntPtr(info);
                IntPtr ctx = Marshal.ReadIntPtr(info, IntPtr.Size);
                if (rec != IntPtr.Zero && ctx != IntPtr.Zero)
                {
                    uint code = (uint)Marshal.ReadInt32(rec);
                    if (code == 0x80000004u)
                    {
                        long dr6 = Marshal.ReadInt64(ctx, 0x68);
                        if ((dr6 & 1) != 0 && _inst != null)
                        {
                            // 诊断：黄条写断点——记录所有写入指令地址（去重），保留断点继续监视
                            if (_inst._hpBarWatchArmed)
                            {
                                try
                                {
                                    long wrip = Marshal.ReadInt64(ctx, CONTEXT_RIP);
                                    lock (_inst._hpBarRips)
                                    {
                                        if (_inst._hpBarRips.Count < 20 && _inst._hpBarRips.Add(wrip))
                                        {
                                            long wrax = Marshal.ReadInt64(ctx, 0x78);
                                            long wrcx = Marshal.ReadInt64(ctx, 0x80);
                                            _inst.Log("ODR_WRITE | rip=0x" + wrip.ToString("X") + " rax=0x" + wrax.ToString("X") + " rcx=0x" + wrcx.ToString("X"));
                                        }
                                    }
                                }
                                catch { }
                                Marshal.WriteInt64(ctx, 0x68, 0); // 清 DR6
                                SetThreadContext(GetCurrentThread(), ctx);
                                return -1; // 继续执行，保留断点
                            }
                            long rip = Marshal.ReadInt64(ctx, CONTEXT_RIP);
                            _inst._watchHitRip = rip;
                            Interlocked.Exchange(ref _inst._watchHitFlag, 1);
                            Marshal.WriteInt64(ctx, CONTEXT_DR0, 0);
                            Marshal.WriteInt64(ctx, CONTEXT_DR7, 0);
                            SetThreadContext(GetCurrentThread(), ctx);
                            return -1;
                        }
                    }
                }
            }
            catch { }
            return 0;
        }

        private void WatchArm()
        {
            try
            {
                byte[] b = new byte[8];
                if (!ReadProcessMemory(_process, (IntPtr)(_base + QuestSlotRva), b, 8, out int r) || r != 8) { Log("WATCH: read qm failed"); return; }
                long qm = BitConverter.ToInt64(b, 0);
                if (qm <= 0) { Log("WATCH: qm null"); return; }
                _watchAddr = (IntPtr)(qm + QuestIdOffset);
                _watchArmed = true;
                _watchRearmAt = 0;
                ApplyWatchToThreads(true);
                Log("WATCH armed on 0x" + ((long)_watchAddr).ToString("X") + " (qm=0x" + qm.ToString("X") + ")");
            }
            catch (Exception ex) { Log("WATCH arm failed: " + ex.Message); }
        }

        // 诊断：对黄条值（对象+0x18）下写断点，记录所有写入指令地址，找"黄条减少"的入口
        private void HpBarWatchArm(long addr)
        {
            try
            {
                if (_vehHandle == IntPtr.Zero)
                {
                    _vehKeepAlive = OnVeh;
                    _vehHandle = AddVectoredExceptionHandler(1, _vehKeepAlive);
                }
                _hpBarWatchArmed = true;
                _watchAddr = (IntPtr)addr;
                ApplyWatchToThreads(true);
                Log("ODR_WRITE armed on 0x" + addr.ToString("X"));
            }
            catch (Exception ex) { Log("ODR_WRITE arm failed: " + ex.Message); }
        }

        private void ApplyWatchToThreads(bool enable)
        {
            int ok = 0, fail = 0;
            try
            {
                foreach (ProcessThread t in Process.GetCurrentProcess().Threads)
                {
                    IntPtr h = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_SET_CONTEXT, false, (uint)t.Id);
                    if (h == IntPtr.Zero) { fail++; continue; }
                    try
                    {
                        if (SuspendThread(h) == -1) { fail++; continue; }
                        IntPtr ctx = Marshal.AllocHGlobal(CONTEXT_SIZE);
                        try
                        {
                            for (int k = 0; k < CONTEXT_SIZE; k += 8) Marshal.WriteInt64(ctx, k, 0);
                            Marshal.WriteInt32(ctx, CONTEXT_FLAGS_OFF, 0x00100010);
                            if (GetThreadContext(h, ctx))
                            {
                                Marshal.WriteInt64(ctx, CONTEXT_DR0, enable ? ((long)_watchAddr) : 0);
                                Marshal.WriteInt64(ctx, CONTEXT_DR7, enable ? 0xD0001L : 0);
                                if (SetThreadContext(h, ctx)) ok++; else fail++;
                            }
                            else fail++;
                        }
                        finally { Marshal.FreeHGlobal(ctx); }
                        ResumeThread(h);
                    }
                    finally { CloseHandle(h); }
                }
            }
            catch { }
            Log("WATCH apply enable=" + enable + " ok=" + ok + " fail=" + fail);
        }

        // ══════════ quest resolver patch: substitute random quest at the write sites ══════════
        private static readonly long[] ResolverSites = { 0x1C89ABE, 0x1C89D32 };
        private static readonly byte[] ResolverOrig = { 0x89, 0x88, 0xC8, 0x0D, 0x00, 0x00 };
        private bool[] _resolverPatched = new bool[ResolverSites.Length];
        private long[] _resolverCave = new long[ResolverSites.Length];
        private long[] _resolverScratch = new long[ResolverSites.Length];
        private bool _resolverAnyPatched;
        private long _sharedTargetMode;
        private uint _resolverMode;

        private void EnsureResolverPatch(bool want)
        {
            try
            {
                bool any = false;
                for (int i = 0; i < ResolverSites.Length; i++)
                {
                    if (!want)
                    {
                        if (_resolverPatched[i]) UnpatchResolverSite(i);
                    }
                    else
                    {
                        if (_resolverPatched[i]) WriteResolverScratch(i);
                        else PatchResolverSite(i);
                    }
                    if (_resolverPatched[i]) any = true;
                }
                _resolverAnyPatched = any;
            }
            catch (Exception ex) { Log("RESOLVER patch failed: " + ex.Message); }
        }

        private void EnsureSharedTargetMode()
        {
            if (_sharedTargetMode != 0) return;
            long hint = _base;
            for (long a = hint - 0x2000000; a < hint + 0x2000000 && _sharedTargetMode == 0; a += 0x10000)
            {
                IntPtr pv = VirtualAlloc((IntPtr)a, (UIntPtr)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                if (pv != IntPtr.Zero) _sharedTargetMode = (long)pv;
            }
            if (_sharedTargetMode == 0)
            {
                IntPtr q = VirtualAlloc(IntPtr.Zero, (UIntPtr)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                _sharedTargetMode = (long)q;
            }
            Log("SHARED target/mode at 0x" + _sharedTargetMode.ToString("X"));
        }
        private void PatchResolverSite(int idx)
        {
            try
            {
                long siteRva = ResolverSites[idx];
                byte[] cur = new byte[6];
                if (!ReadProcessMemory(_process, (IntPtr)(_base + siteRva), cur, 6, out int r) || r != 6) { Log("RESOLVER[" + idx + "]: read failed"); return; }
                for (int i = 0; i < 6; i++)
                {
                    if (cur[i] != ResolverOrig[i]) { Log("RESOLVER[" + idx + "]: sig mismatch " + BitConverter.ToString(cur)); return; }
                }
                long hint = _base + siteRva;
                long caveAddr = 0;
                for (long a = hint - 0x2000000; a < hint + 0x2000000 && caveAddr == 0; a += 0x10000)
                {
                    IntPtr pv = VirtualAlloc((IntPtr)a, (UIntPtr)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                    if (pv != IntPtr.Zero) caveAddr = (long)pv;
                }
                if (caveAddr == 0) { Log("RESOLVER[" + idx + "]: VirtualAlloc failed"); return; }
                _resolverCave[idx] = caveAddr;
                EnsureSharedTargetMode();
                _resolverScratch[idx] = _sharedTargetMode;
                byte[] code = new byte[47];
                int o = 0;
                code[o++] = 0x9C;
                code[o++] = 0x52;
                code[o++] = 0x81; code[o++] = 0xFE; code[o++] = 0x00; code[o++] = 0x00; code[o++] = 0xF0; code[o++] = 0x00;
                code[o++] = 0x75; code[o++] = 0x18;
                code[o++] = 0x8B; code[o++] = 0x15;
                long disp = _sentinelScratch - (caveAddr + 16);
                byte[] dd = BitConverter.GetBytes((int)disp);
                code[o++] = dd[0]; code[o++] = dd[1]; code[o++] = dd[2]; code[o++] = dd[3];
                code[o++] = 0xC7; code[o++] = 0x05;
                long dispMode = (_sentinelScratch + 4) - (caveAddr + 26);
                byte[] dm = BitConverter.GetBytes((int)dispMode);
                code[o++] = dm[0]; code[o++] = dm[1]; code[o++] = dm[2]; code[o++] = dm[3];
                code[o++] = 0x01; code[o++] = 0x00; code[o++] = 0x00; code[o++] = 0x00;
                code[o++] = 0x89; code[o++] = 0x90; code[o++] = 0xC8; code[o++] = 0x0D; code[o++] = 0x00; code[o++] = 0x00;
                code[o++] = 0xEB; code[o++] = 0x08;
                code[o++] = 0x89; code[o++] = 0xB0; code[o++] = 0xC8; code[o++] = 0x0D; code[o++] = 0x00; code[o++] = 0x00;
                code[o++] = 0x5A;
                code[o++] = 0x9D;
                code[o++] = 0xE9;
                long back = (_base + SentinelPatchRva + 6) - (caveAddr + o + 4);
                byte[] bb = BitConverter.GetBytes((int)back);
                code[o++] = bb[0]; code[o++] = bb[1]; code[o++] = bb[2]; code[o++] = bb[3];                if (!WriteMem(caveAddr, code)) { Log("RESOLVER[" + idx + "]: cave write failed"); return; }
                WriteResolverScratch(idx);
                long patchAddr = _base + siteRva;
                byte[] patch = new byte[6];
                patch[0] = 0xE9;
                int rel = (int)(caveAddr - (patchAddr + 5));
                byte[] pb = BitConverter.GetBytes(rel);
                patch[1] = pb[0]; patch[2] = pb[1]; patch[3] = pb[2]; patch[4] = pb[3];
                patch[5] = 0x90;
                uint oldProt;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, PAGE_EXECUTE_READWRITE, out oldProt);
                bool ok = WriteProcessMemory(_process, (IntPtr)patchAddr, patch, 6, out int w) && w == 6;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, oldProt, out _);
                if (!ok) { Log("RESOLVER[" + idx + "]: patch write failed"); return; }
                _resolverPatched[idx] = true;
                Log("RESOLVER[" + idx + "] patched site=0x" + siteRva.ToString("X") + " cave=0x" + caveAddr.ToString("X") + " target=0x" + _targetQuestId.ToString("X8"));
            }
            catch (Exception ex) { Log("RESOLVER[" + idx + "] failed: " + ex.Message); }
        }

        private void WriteResolverScratch(int idx)
        {
            try
            {
                if (_resolverScratch[idx] == 0) return;
                WriteMem(_resolverScratch[idx], BitConverter.GetBytes(_targetQuestId));
            }
            catch { }
        }

        private void UnpatchResolverSite(int idx)
        {
            try
            {
                long patchAddr = _base + ResolverSites[idx];
                uint oldProt;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, PAGE_EXECUTE_READWRITE, out oldProt);
                WriteProcessMemory(_process, (IntPtr)patchAddr, ResolverOrig, 6, out _);
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, oldProt, out _);
                _resolverPatched[idx] = false;
                Log("RESOLVER[" + idx + "] unpatched");
            }
            catch (Exception ex) { Log("RESOLVER[" + idx + "] unpatch failed: " + ex.Message); }
        }

        // ══════════ diagnostic: IAT hook for PartyWin!PartyEndpointSendMessage (8-arg C signature) ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int PartySendFn(IntPtr self, uint targetCount, IntPtr targets, uint options, IntPtr queuingConfig, IntPtr dataBuffers, uint dataBufferCount, IntPtr messageIdentifier);
        private static PartySendFn _partySendCb;
        private static IntPtr _partySendOrig;
        private bool _partyIatHooked;

        private byte[] ReadMemBytes(long addr, int len)
        {
            byte[] b = new byte[len];
            if (!ReadProcessMemory(_process, (IntPtr)addr, b, len, out int r) || r <= 0) return null;
            return b;
        }

        private string ReadAscii(long addr, int max)
        {
            byte[] b = ReadMemBytes(addr, max);
            if (b == null) return null;
            int n = Array.IndexOf(b, (byte)0);
            if (n < 0) n = b.Length;
            return System.Text.Encoding.ASCII.GetString(b, 0, n);
        }

        private void InitPartyIatHook()
        {
            if (_partyIatHooked) return;
            try
            {
                if (_base == 0) return;
                byte[] hdr = ReadMemBytes(_base, 0x2000);
                if (hdr == null) return;
                int peOff = BitConverter.ToInt32(hdr, 0x3C);
                int coff = peOff + 4;
                int optSize = BitConverter.ToUInt16(hdr, coff + 16);
                int opt = coff + 20;
                uint importRva = BitConverter.ToUInt32(hdr, opt + 0x78);
                if (importRva == 0) { Log("PARTY IAT: no import dir"); return; }
                long desc = _base + importRva;
                for (int d = 0; d < 200; d++)
                {
                    long dc = desc + d * 20;
                    byte[] db = ReadMemBytes(dc, 20);
                    if (db == null) break;
                    int nameRva = BitConverter.ToInt32(db, 12);
                    int oftRva = BitConverter.ToInt32(db, 0);
                    int ftRva = BitConverter.ToInt32(db, 16);
                    if (nameRva == 0) break;
                    string dll = ReadAscii(_base + nameRva, 64);
                    if (dll == null || !dll.Equals("PartyWin.dll", StringComparison.OrdinalIgnoreCase)) continue;
                    long thunkAddr = _base + (oftRva != 0 ? oftRva : ftRva);
                    for (int i = 0; i < 500; i++)
                    {
                        byte[] tb = ReadMemBytes(thunkAddr + i * 8, 8);
                        if (tb == null) break;
                        long thunk = BitConverter.ToInt64(tb, 0);
                        if (thunk == 0) break;
                        if (thunk < 0) continue;
                        string fn = ReadAscii(_base + (thunk & 0x7FFFFFFF) + 2, 128);
                        if (fn == null || !fn.Equals("PartyEndpointSendMessage", StringComparison.Ordinal)) continue;
                        long iatAddr = _base + ftRva + i * 8;
                        byte[] ob = ReadMemBytes(iatAddr, 8);
                        if (ob == null) { Log("PARTY IAT: read iat failed"); return; }
                        _partySendOrig = (IntPtr)BitConverter.ToInt64(ob, 0);
                        _partySendCb = OnPartySendIat;
                        IntPtr cbPtr = Marshal.GetFunctionPointerForDelegate(_partySendCb);
                        uint oldProt;
                        VirtualProtect((IntPtr)iatAddr, (UIntPtr)8, PAGE_EXECUTE_READWRITE, out oldProt);
                        bool ok = WriteProcessMemory(_process, (IntPtr)iatAddr, BitConverter.GetBytes((long)cbPtr), 8, out int w) && w == 8;
                        VirtualProtect((IntPtr)iatAddr, (UIntPtr)8, oldProt, out _);
                        if (ok)
                        {
                            _partyIatHooked = true;
                            Log("PARTY IAT hooked(8arg) at 0x" + iatAddr.ToString("X") + " orig=0x" + ((long)_partySendOrig).ToString("X"));
                        }
                        else Log("PARTY IAT: write failed");
                        return;
                    }
                    Log("PARTY IAT: function not found in PartyWin imports");
                    return;
                }
                Log("PARTY IAT: PartyWin.dll not imported");
            }
            catch (Exception ex) { Log("PARTY IAT failed: " + ex.Message); }
        }

        private static int OnPartySendIat(IntPtr self, uint targetCount, IntPtr targets, uint options, IntPtr queuingConfig, IntPtr dataBuffers, uint dataBufferCount, IntPtr messageIdentifier)
        {
            try
            {
                if (dataBuffers != IntPtr.Zero && dataBufferCount > 0 && dataBufferCount <= 16 && _inst != null)
                {
                    for (int b = 0; b < dataBufferCount; b++)
                    {
                        byte[] entry = _inst.ReadMemBytes((long)dataBuffers + b * 16, 16);
                        if (entry == null) break;
                        long ptr = BitConverter.ToInt64(entry, 0);
                        uint len = BitConverter.ToUInt32(entry, 8);
                        if (ptr == 0 || len == 0 || len > 0x10000) continue;
                        byte[] buf = new byte[len];
                        if (!ReadProcessMemory(_inst._process, (IntPtr)ptr, buf, (int)len, out int r) || r != (int)len) continue;
                        var hits = new System.Text.StringBuilder();
                        for (int i = 0; i + 4 <= buf.Length; i += 4)
                        {
                            uint v = BitConverter.ToUInt32(buf, i);
                            if (v >= 0x00400000u && v <= 0x00410000u)
                                hits.Append(" qid@" + i.ToString("X") + "=0x" + v.ToString("X8"));
                        }
                        if (hits.Length > 0)
                        {
                            var hex = new System.Text.StringBuilder();
                            int n = Math.Min(buf.Length, 128);
                            for (int i = 0; i < n; i++) hex.Append(buf[i].ToString("X2"));
                            _inst.Log("PARTY_MSG buf=" + b + " len=" + len + hits.ToString() + " head=" + hex);
                        }
                    }
                }
            }
            catch { }
            try
            {
                var orig = (PartySendFn)Marshal.GetDelegateForFunctionPointer(_partySendOrig, typeof(PartySendFn));
                return orig(self, targetCount, targets, options, queuingConfig, dataBuffers, dataBufferCount, messageIdentifier);
            }
            catch { return -1; }
        }

        // ══════════ diagnostic: hook game's Party send wrapper (RVA 0x2514270) ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int WrapSendFn(IntPtr self, IntPtr msg, IntPtr a3, IntPtr a4);
        private IHook<WrapSendFn> _wrapSendHook;
        private long _wrapSendRva = 0x2514270;

        private void InitWrapSendHook()
        {
            try
            {
                if (_hooks == null) return;
                long addr = _base + _wrapSendRva;
                byte[] sig = new byte[4];
                if (!ReadProcessMemory(_process, (IntPtr)addr, sig, 4, out int r) || r != 4) { Log("WRAP_SEND: read failed"); return; }
                if (sig[0] != 0x41 || sig[1] != 0x57 || sig[2] != 0x41 || sig[3] != 0x56) { Log("WRAP_SEND: sig mismatch"); return; }
                _wrapSendHook = _hooks.CreateHook<WrapSendFn>(OnWrapSend, addr);
                _wrapSendHook.Activate();
                Log("WRAP_SEND hook at 0x" + addr.ToString("X"));
            }
            catch (Exception ex) { Log("WRAP_SEND hook failed: " + ex.Message); }
        }

        private static int _wrapLogCount;
        private static readonly System.Collections.Generic.HashSet<string> _wrapSeen = new System.Collections.Generic.HashSet<string>();
        private static long _captureUntil;
        private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _wrapLogQueue = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // ── 抓包调试：RuntimeConfig.CapturePackets=true 时把所有小包记到日志 ──
        private volatile bool _capturePackets;
        private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _capQueue = new System.Collections.Concurrent.ConcurrentQueue<string>();
        private static long _capCount;
        private static long _capLastTick;

        private bool TryReadWrapPacket(IntPtr msg, out long size, out string hex)
        {
            size = 0; hex = null;
            if (msg == IntPtr.Zero) return false;
            byte[] mb = ReadMemBytes((long)msg, 0x20);
            if (mb == null) return false;
            long dataPtr = BitConverter.ToInt64(mb, 0x00);
            size = BitConverter.ToInt64(mb, 0x10);
            if (size <= 0 || size > 0x4000 || dataPtr <= 0x10000 || dataPtr >= 0x7FFFFFFFFFFF) return false;
            byte[] d = ReadMemBytes(dataPtr, (int)size);
            if (d == null) return false;
            var sb = new System.Text.StringBuilder(d.Length * 2);
            for (int i = 0; i < d.Length; i++) sb.Append(d[i].ToString("X2"));
            hex = sb.ToString();
            return true;
        }

        private int OnWrapSend(IntPtr self, IntPtr msg, IntPtr a3, IntPtr a4)
        {
            if (!_diagWrapSend) { try { return _wrapSendHook.OriginalFunction(self, msg, a3, a4); } catch { return 0; } }
            try
            {
                // 抓包调试模式：限速 50 条/秒、总计 20000 条
                if (_capturePackets && Interlocked.Read(ref _capCount) < 20000)
                {
                    long now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref _capLastTick) >= 20)
                    {
                        Interlocked.Exchange(ref _capLastTick, now);
                        long size; string hex;
                        if (TryReadWrapPacket(msg, out size, out hex))
                        {
                            Interlocked.Increment(ref _capCount);
                            if (hex.Length > 512) hex = hex.Substring(0, 512);
                            if (_capQueue.Count < 4000) _capQueue.Enqueue("CAPTURE size=" + size + " data=" + hex);
                        }
                    }
                }
                if (!_capturePackets && msg != IntPtr.Zero && _wrapLogCount < 500 && _wrapLogQueue.Count < 200)
                {
                    byte[] mb = ReadMemBytes((long)msg, 0x20);
                    if (mb != null)
                    {
                        long dataPtr = BitConverter.ToInt64(mb, 0x00);
                        long size = BitConverter.ToInt64(mb, 0x10);
                        if (size > 0 && size <= 0x4000 && dataPtr > 0x10000 && dataPtr < 0x7FFFFFFFFFFF)
                        {
                            byte[] d = ReadMemBytes(dataPtr, (int)size);
                            if (d != null)
                            {
                                var hex = new System.Text.StringBuilder();
                                for (int i = 0; i < d.Length; i++) hex.Append(d[i].ToString("X2"));
                                string hs = hex.ToString();
                                bool isNew = false;
                                lock (_wrapSeen) { if (_wrapSeen.Count < 400 && !_wrapSeen.Contains(hs)) { _wrapSeen.Add(hs); isNew = true; } }
                                if (isNew)
                                {
                                    _wrapLogCount++;
                                    _wrapLogQueue.Enqueue("WRAP_WIN size=" + size + " payload=" + hs);
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            try { return _wrapSendHook.OriginalFunction(self, msg, a3, a4); }
            catch { return 0; }
        }
        // ══════════ diagnostic: hook GetProcAddress to log dynamic Party/PlayFab loads ══════════
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr GetProcAddrFn(IntPtr hModule, IntPtr procName);
        private IHook<GetProcAddrFn> _gpaHook;
        private long _partyBase;
        private long _playfabBase;
        private bool _gpaHooked;

        private void InitGpaHook()
        {
            if (_gpaHooked) return;
            try
            {
                if (_hooks == null) return;
                _partyBase = (long)GetModuleHandle("PartyWin.dll");
                _playfabBase = (long)GetModuleHandle("PlayFabMultiplayerWin.dll");
                IntPtr k32 = GetModuleHandle("kernel32.dll");
                IntPtr gpa = GetProcAddress(k32, "GetProcAddress");
                if (gpa == IntPtr.Zero) { Log("GPA: not found"); return; }
                _gpaHook = _hooks.CreateHook<GetProcAddrFn>(OnGpa, (long)gpa);
                _gpaHook.Activate();
                _gpaHooked = true;
                Log("GPA hook at 0x" + ((long)gpa).ToString("X") + " party=0x" + _partyBase.ToString("X") + " playfab=0x" + _playfabBase.ToString("X"));
            }
            catch (Exception ex) { Log("GPA hook failed: " + ex.Message); }
        }

        private IntPtr OnGpa(IntPtr hModule, IntPtr procName)
        {
            try
            {
                long h = (long)hModule;
                if (procName != IntPtr.Zero && (h == _partyBase || h == _playfabBase))
                {
                    string name = ReadAscii((long)procName, 128);
                    if (name != null) _wrapLogQueue.Enqueue("GPA_RESOLVE mod=" + (h == _partyBase ? "PartyWin" : "PlayFab") + " fn=" + name);
                }
            }
            catch { }
            try { return _gpaHook.OriginalFunction(hModule, procName); }
            catch { return IntPtr.Zero; }
        }

        // ══════════ sentinel writer patch: replace 0xF00000 with target at accept ══════════
        private const long SentinelPatchRva = 0x7915C1;
        private static readonly byte[] SentinelOrig = { 0x89, 0xB0, 0xC8, 0x0D, 0x00, 0x00 };
        private bool _sentinelPatched;
        private long _sentinelCave;
        private long _sentinelScratch;

        private void EnsureSentinelPatch(bool want)
        {
            try
            {
                if (!want)
                {
                    if (_sentinelPatched) UnpatchSentinelSite();
                    return;
                }
                if (_sentinelPatched) { WriteMem(_sentinelScratch, BitConverter.GetBytes(_targetQuestId)); return; }
                byte[] cur = new byte[6];
                if (!ReadProcessMemory(_process, (IntPtr)(_base + SentinelPatchRva), cur, 6, out int r) || r != 6) { Log("SENTINEL: read failed"); return; }
                for (int i = 0; i < 6; i++) if (cur[i] != SentinelOrig[i]) { Log("SENTINEL: sig mismatch " + BitConverter.ToString(cur)); return; }
                long hint = _base + SentinelPatchRva;
                long caveAddr = 0;
                for (long a = hint - 0x2000000; a < hint + 0x2000000 && caveAddr == 0; a += 0x10000)
                {
                    IntPtr pv = VirtualAlloc((IntPtr)a, (UIntPtr)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                    if (pv != IntPtr.Zero) caveAddr = (long)pv;
                }
                if (caveAddr == 0) { Log("SENTINEL: VirtualAlloc failed"); return; }
                _sentinelCave = caveAddr;
                _sentinelScratch = caveAddr + 0x40;
                byte[] code = new byte[37];
                int o = 0;
                code[o++] = 0x9C;
                code[o++] = 0x52;
                code[o++] = 0x81; code[o++] = 0xFE; code[o++] = 0x00; code[o++] = 0x00; code[o++] = 0xF0; code[o++] = 0x00;
                code[o++] = 0x75; code[o++] = 0x0E;
                code[o++] = 0x8B; code[o++] = 0x15;
                long disp = _sentinelScratch - (caveAddr + 16);
                byte[] dd = BitConverter.GetBytes((int)disp);
                code[o++] = dd[0]; code[o++] = dd[1]; code[o++] = dd[2]; code[o++] = dd[3];
                code[o++] = 0x89; code[o++] = 0x90; code[o++] = 0xC8; code[o++] = 0x0D; code[o++] = 0x00; code[o++] = 0x00;
                code[o++] = 0xEB; code[o++] = 0x06;
                code[o++] = 0x89; code[o++] = 0xB0; code[o++] = 0xC8; code[o++] = 0x0D; code[o++] = 0x00; code[o++] = 0x00;
                code[o++] = 0x5A;
                code[o++] = 0x9D;
                code[o++] = 0xE9;
                long back = (_base + SentinelPatchRva + 6) - (caveAddr + o + 4);
                byte[] bb = BitConverter.GetBytes((int)back);
                code[o++] = bb[0]; code[o++] = bb[1]; code[o++] = bb[2]; code[o++] = bb[3];
                if (!WriteMem(caveAddr, code)) { Log("SENTINEL: cave write failed"); return; }
                WriteMem(_sentinelScratch, BitConverter.GetBytes(_targetQuestId));
                long patchAddr = _base + SentinelPatchRva;
                byte[] patch = new byte[6];
                patch[0] = 0xE9;
                int rel = (int)(caveAddr - (patchAddr + 5));
                byte[] pb = BitConverter.GetBytes(rel);
                patch[1] = pb[0]; patch[2] = pb[1]; patch[3] = pb[2]; patch[4] = pb[3];
                patch[5] = 0x90;
                uint oldProt;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, PAGE_EXECUTE_READWRITE, out oldProt);
                bool ok = WriteProcessMemory(_process, (IntPtr)patchAddr, patch, 6, out int w) && w == 6;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, oldProt, out _);
                if (!ok) { Log("SENTINEL: patch write failed"); return; }
                _sentinelPatched = true;
                Log("SENTINEL patched cave=0x" + caveAddr.ToString("X") + " target=0x" + _targetQuestId.ToString("X8"));
            }
            catch (Exception ex) { Log("SENTINEL failed: " + ex.Message); }
        }

        private void UnpatchSentinelSite()
        {
            try
            {
                long patchAddr = _base + SentinelPatchRva;
                uint oldProt;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, PAGE_EXECUTE_READWRITE, out oldProt);
                WriteProcessMemory(_process, (IntPtr)patchAddr, SentinelOrig, 6, out _);
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)6, oldProt, out _);
                _sentinelPatched = false;
                Log("SENTINEL unpatched");
            }
            catch (Exception ex) { Log("SENTINEL unpatch failed: " + ex.Message); }
        }

        // ══════════ roll-site patch: substitute quest ID BEFORE the network message is built ══════════
        private const long RollSiteRva = 0x1C89C87;
        private static readonly byte[] RollOrig = { 0x8B, 0x44, 0x24, 0x20, 0x89, 0x46, 0x34 };
        private bool _rollPatched;
        private long _rollCave;

        private void EnsureRollPatch(bool want)
        {
            try
            {
                if (!want) { if (_rollPatched) UnpatchRollSite(); return; }
                if (_rollPatched)
                {
                    if (_sharedTargetMode != 0) WriteMem(_sharedTargetMode, BitConverter.GetBytes(_targetQuestId));
                    return;
                }
                byte[] cur = new byte[7];
                if (!ReadProcessMemory(_process, (IntPtr)(_base + RollSiteRva), cur, 7, out int r) || r != 7) { Log("ROLL: read failed"); return; }
                for (int i = 0; i < 7; i++) if (cur[i] != RollOrig[i]) { Log("ROLL: sig mismatch " + BitConverter.ToString(cur)); return; }
                EnsureSharedTargetMode();
                if (_sharedTargetMode == 0) { Log("ROLL: no shared block"); return; }
                long hint = _base + RollSiteRva;
                long caveAddr = 0;
                for (long a = hint - 0x2000000; a < hint + 0x2000000 && caveAddr == 0; a += 0x10000)
                {
                    IntPtr pv = VirtualAlloc((IntPtr)a, (UIntPtr)0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                    if (pv != IntPtr.Zero) caveAddr = (long)pv;
                }
                if (caveAddr == 0) { Log("ROLL: VirtualAlloc failed"); return; }
                _rollCave = caveAddr;
                byte[] code = new byte[27];
                int o = 0;
                code[o++] = 0x8B; code[o++] = 0x44; code[o++] = 0x24; code[o++] = 0x20;          // mov eax,[rsp+0x20]
                code[o++] = 0x83; code[o++] = 0x3D;                                                   // cmp dword [rip+mode],0
                long dm = (_sharedTargetMode + 4) - (caveAddr + 11);
                byte[] dmb = BitConverter.GetBytes((int)dm);
                code[o++] = dmb[0]; code[o++] = dmb[1]; code[o++] = dmb[2]; code[o++] = dmb[3];
                code[o++] = 0x00;
                code[o++] = 0x74; code[o++] = 0x06;                                                   // je skip
                code[o++] = 0x8B; code[o++] = 0x05;                                                   // mov eax,[rip+target]
                long dt = _sharedTargetMode - (caveAddr + 19);
                byte[] dtb = BitConverter.GetBytes((int)dt);
                code[o++] = dtb[0]; code[o++] = dtb[1]; code[o++] = dtb[2]; code[o++] = dtb[3];
                code[o++] = 0x89; code[o++] = 0x46; code[o++] = 0x34;                                 // mov [rsi+0x34],eax
                code[o++] = 0xE9;                                                                     // jmp back
                long back = (_base + RollSiteRva + 7) - (caveAddr + 27);
                byte[] bb = BitConverter.GetBytes((int)back);
                code[o++] = bb[0]; code[o++] = bb[1]; code[o++] = bb[2]; code[o++] = bb[3];
                if (!WriteMem(caveAddr, code)) { Log("ROLL: cave write failed"); return; }
                WriteMem(_sharedTargetMode, BitConverter.GetBytes(_targetQuestId));
                long patchAddr = _base + RollSiteRva;
                byte[] patch = new byte[7];
                patch[0] = 0xE9;
                int rel = (int)(caveAddr - (patchAddr + 5));
                byte[] pb = BitConverter.GetBytes(rel);
                patch[1] = pb[0]; patch[2] = pb[1]; patch[3] = pb[2]; patch[4] = pb[3];
                patch[5] = 0x90; patch[6] = 0x90;
                uint oldProt;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)7, PAGE_EXECUTE_READWRITE, out oldProt);
                bool ok = WriteProcessMemory(_process, (IntPtr)patchAddr, patch, 7, out int w) && w == 7;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)7, oldProt, out _);
                if (!ok) { Log("ROLL: patch write failed"); return; }
                _rollPatched = true;
                Log("ROLL patched cave=0x" + caveAddr.ToString("X") + " target=0x" + _targetQuestId.ToString("X8"));
            }
            catch (Exception ex) { Log("ROLL failed: " + ex.Message); }
        }

        private void UnpatchRollSite()
        {
            try
            {
                long patchAddr = _base + RollSiteRva;
                uint oldProt;
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)7, PAGE_EXECUTE_READWRITE, out oldProt);
                WriteProcessMemory(_process, (IntPtr)patchAddr, RollOrig, 7, out _);
                VirtualProtect((IntPtr)patchAddr, (UIntPtr)7, oldProt, out _);
                _rollPatched = false;
                Log("ROLL unpatched");
            }
            catch (Exception ex) { Log("ROLL unpatch failed: " + ex.Message); }
        }

        // ══════════ 永久攻击UP Buff（原生 ApplyBuff，参考扎斯巴 mod）══════════
        // 2026-12-04 游戏更新到 2.1.1.0 后全部重定位（旧值见行尾注释）
        // 定位依据：Ultimate 0.9.9（已适配 2.1.1）的 AOB 特征库 + 旧版函数间隔规律
        private const long EnemyUpdateRva = 43477344;        // 0x2976960  (2.0.6 是 43096304 / 0x29198F0)
        private const long ApplyBuffRva = 12518800;          // 0xBF0590（2.0.6 是 12374640 / 0xBCD270，序言 16 字节完全一致）
        private const int BuffMgrOffset = 3320;

        private static readonly System.Collections.Generic.Dictionary<long, (long Hp, long Net)> HpCompVtables = new System.Collections.Generic.Dictionary<long, (long Hp, long Net)>{{ 95616592L, (95618504L, 95620312L) }, { 95624432L, (95626344L, 95628152L) }, { 95632192L, (95634104L, 95635912L) }, { 95639840L, (95641752L, 95643560L) }, { 95647552L, (95649464L, 95651272L) }, { 95655240L, (95657480L, 95659288L) }
            , { 102031768L, (98077320L, 98079128L) }, { 102033720L, (98083176L, 98084984L) }, { 102035656L, (95672104L, 95673912L) }, { 102040200L, (95683800L, 95685608L) }, { 94098080L, (94099992L, 94101800L) }, { 94918752L, (94920664L, 94922472L) }
            , { 95692704L, (95694616L, 95696424L) }, { 95701728L, (95703640L, 95705448L) }, { 102049960L, (95720360L, 95722168L) }, { 102042472L, (95393624L, 95395432L) }, { 102047464L, (95709992L, 95711800L) }, { 102059280L, (95747256L, 95749064L) }
            , { 102061264L, (98090904L, 98092712L) }, { 102063248L, (98096504L, 98098312L) }, { 102065232L, (98103560L, 98105368L) }, { 102067216L, (98107704L, 98109512L) }, { 102057296L, (95741656L, 95743464L) }, { 102069192L, (95751400L, 95753208L) }
            , { 102073224L, (95761880L, 95763688L) }, { 95405448L, (95407688L, 95409496L) }, { 102075232L, (95776040L, 95777848L) }, { 102077248L, (95780616L, 95782424L) }, { 102083296L, (98116296L, 98118104L) }, { 102079264L, (95786872L, 95788680L) }
            , { 102081280L, (95793288L, 95795096L) }, { 102085304L, (95800408L, 95802216L) }, { 102089208L, (95816040L, 95817848L) }, { 102017920L, (95538392L, 95540200L) }, { 102019904L, (95544456L, 95546264L) }, { 102021888L, (95550520L, 95552328L) }
            , { 102027840L, (98125032L, 98126840L) }, { 102023872L, (95823320L, 95825128L) }, { 102025856L, (95829400L, 95831208L) }, { 95556880L, (95558792L, 95560600L) }, { 96789936L, (96791848L, 96793656L) }, { 101996016L, (95835480L, 95837288L) }
            , { 101997968L, (95841816L, 95843624L) }, { 95851224L, (95853464L, 95855272L) }, { 95418568L, (95420808L, 95422616L) }, { 95428760L, (95431000L, 95432808L) }, { 102207976L, (95098664L, 95100472L) }, { 102217832L, (95873928L, 95875736L) }
            , { 102215368L, (95867320L, 95869128L) }, { 102220296L, (95884920L, 95886728L) }, { 102210440L, (95438184L, 95439992L) }, { 102222760L, (96781560L, 96783368L) }, { 102212904L, (95444712L, 95446520L) }, { 95908408L, (95910648L, 95912456L) }
            , { 94897080L, (94899320L, 94901128L) }, { 94907544L, (94909784L, 94911592L) }, { 95952752L, (95954664L, 95956472L) }, { 102254008L, (96071336L, 96073144L) }, { 102256472L, (96078536L, 96080344L) }, { 96092328L, (96094568L, 96096376L) }
            , { 96110112L, (96112024L, 96113832L) }, { 96117864L, (96120104L, 96121912L) }, { 96101888L, (96103800L, 96105608L) }, { 98134008L, (98136248L, 98138056L) }, { 96129776L, (96131688L, 96133496L) }, { 96456592L, (96458504L, 96460312L) }
            , { 98142560L, (98144472L, 98146280L) }, { 97854768L, (97856680L, 97858488L) }, { 95457608L, (95459848L, 95461656L) }, { 102109760L, (96138456L, 96140264L) }, { 96157480L, (96159720L, 96161528L) }, { 95016584L, (95018824L, 95020632L) }
            , { 102258992L, (96247400L, 96249208L) }, { 95989464L, (95991704L, 95993512L) }, { 96345664L, (96347576L, 96349384L) }, { 102198752L, (96353864L, 96355672L) }, { 102193824L, (95470536L, 95472344L) }, { 102203680L, (98151864L, 98153672L) }
            , { 102201216L, (96806712L, 96808520L) }, { 102010744L, (95480424L, 95482232L) }, { 102013176L, (96369320L, 96371128L) }, { 96392984L, (96395224L, 96397032L) }, { 102122224L, (96410760L, 96412568L) }, { 102120272L, (96405512L, 96407320L) }
            , { 102124176L, (96414824L, 96416632L) }, { 102126128L, (96420104L, 96421912L) }, { 102128080L, (98168536L, 98170344L) }, { 94278552L, (94280792L, 94282600L) }, { 95103456L, (95105368L, 95107176L) }, { 95111232L, (95113144L, 95114952L) }
            , { 95571800L, (95574040L, 95575848L) }, { 94341016L, (94343256L, 94345064L) }, { 95488216L, (95490456L, 95492264L) }, { 96634040L, (96636280L, 96638088L) }, { 96670304L, (96672216L, 96674024L) }, { 96677640L, (96679880L, 96681688L) }
            , { 102144856L, (95501208L, 95503016L) }, { 96689184L, (96691096L, 96692904L) }, { 96769184L, (96771096L, 96772904L) }, { 102071208L, (95757544L, 95759352L) }, { 89241984L, (89243896L, 89245704L) }, { 94114760L, (94117000L, 94118808L) }
            , { 102044968L, (95400344L, 95402152L) }, { 102015936L, (95533960L, 95535768L) }, { 102196288L, (95475448L, 95477256L) }, { 102251544L, (95451528L, 95453336L) }, { 102037928L, (95678696L, 95680504L) }, { 102029816L, (95667544L, 95669352L) }
            , { 102055312L, (95737608L, 95739416L) }, { 102087256L, (95806120L, 95807928L) }, { 102132544L, (96544232L, 96546040L) }, { 102113728L, (96150312L, 96152120L) } };
        private static readonly System.Collections.Generic.Dictionary<long, long> EnemyMgrVtables = new System.Collections.Generic.Dictionary<long, long>
        {
            { 95616592L, 95621168L },{ 95624432L, 95629008L },{ 95632192L, 95636768L },{ 95639840L, 95644416L },{ 95647552L, 95652128L },{ 95655240L, 95660144L },{ 102031768L, 98079984L },{ 102033720L, 98085840L },{ 102035656L, 95674768L },{ 102040200L, 95686464L },{ 94098080L, 94102656L },{ 94918752L, 94923328L },{ 95692704L, 95697280L },{ 95701728L, 95706304L },{ 102049960L, 95723024L },{ 102042472L, 95396288L },{ 102047464L, 95712656L },{ 102059280L, 95749920L },{ 102061264L, 98093568L },{ 102063248L, 98099168L },{ 102065232L, 98106224L },{ 102067216L, 98110368L },{ 102057296L, 95744320L },{ 102069192L, 95754064L },{ 102073224L, 95764544L },{ 95405448L, 95410352L },{ 102075232L, 95778704L },{ 102077248L, 95783280L },{ 102083296L, 98118960L },{ 102079264L, 95789536L },{ 102081280L, 95795952L },{ 102085304L, 95803072L },{ 102089208L, 95818704L },{ 102017920L, 95541056L },{ 102019904L, 95547120L },{ 102021888L, 95553184L },{ 102027840L, 98127696L },{ 102023872L, 95825984L },{ 102025856L, 95832064L },{ 95556880L, 95561456L },{ 96789936L, 96794512L },{ 101996016L, 95838144L },{ 101997968L, 95844480L },{ 95851224L, 95856128L },{ 95418568L, 95423472L },{ 95428760L, 95433664L },{ 102207976L, 95101328L },{ 102217832L, 95876592L },{ 102215368L, 95869984L },{ 102220296L, 95887584L },{ 102210440L, 95440848L },{ 102222760L, 96784224L },{ 102212904L, 95447376L },{ 95908408L, 95913312L },{ 94897080L, 94901984L },{ 94907544L, 94912448L },{ 95952752L, 95957328L },{ 102254008L, 96074000L },{ 102256472L, 96081200L },{ 96092328L, 96097232L },{ 96110112L, 96114688L },{ 96117864L, 96122768L },{ 96101888L, 96106464L },{ 98134008L, 98138912L },{ 96129776L, 96134352L },{ 96456592L, 96461168L },{ 98142560L, 98147136L },{ 97854768L, 97859344L },{ 95457608L, 95462512L },{ 102109760L, 96141120L },{ 96157480L, 96162384L },{ 95016584L, 95021488L },{ 102258992L, 96250064L },{ 95989464L, 95994368L },{ 96345664L, 96350240L },{ 102198752L, 96356528L },{ 102193824L, 95473200L },{ 102203680L, 98154528L },{ 102201216L, 96809376L },{ 102010744L, 95483088L },{ 102013176L, 96371984L },{ 96392984L, 96397888L },{ 102122224L, 96413424L },{ 102120272L, 96408176L },{ 102124176L, 96417488L },{ 102126128L, 96422768L },{ 102128080L, 98171200L },{ 94278552L, 94283456L },{ 95103456L, 95108032L },{ 95111232L, 95115808L },{ 95571800L, 95576704L },{ 94341016L, 94345920L },{ 94925960L, 94930864L },{ 94937560L, 94942464L },{ 95488216L, 95493120L },{ 96634040L, 96638944L },{ 96670304L, 96674880L },{ 96677640L, 96682544L },{ 102144856L, 95503872L },{ 96689184L, 96693760L },{ 96769184L, 96773760L },{ 102071208L, 95760208L },{ 89241984L, 89246560L },{ 94114760L, 94119664L },{ 102044968L, 95403008L },{ 102015936L, 95536624L },{ 102196288L, 95478112L },{ 102251544L, 95454192L },{ 102037928L, 95681360L },{ 102029816L, 95670208L },{ 102055312L, 95740272L },{ 102087256L, 95808784L },{ 102132544L, 96546896L }, { 102113728L, 96152976L }
        };

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void EnemyUpdateFn(IntPtr manager, float deltaSeconds);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ApplyBuffFn(IntPtr manager, IntPtr result, int statusId, IntPtr source, float duration, int sourceTag, int parameter, IntPtr begin, IntPtr end, byte clearProtected, byte suppressNetworkBroadcast, byte optionC, byte optionD, byte skipSourceAdjustment, byte force);

        private IHook<EnemyUpdateFn> _enemyUpdateHook;
        private ApplyBuffFn _applyBuffFn;
        private bool _buffHooked;
        private readonly System.Collections.Generic.HashSet<long> _buffedActors = new System.Collections.Generic.HashSet<long>();
        private readonly System.Collections.Generic.HashSet<long> _stunBuffActors = new System.Collections.Generic.HashSet<long>();
        private double _atkBuffMult = 1.0;
        private double _stunSlotCached = 1.0;

        // ══════════ 血量缩放：主机权威 + 原生 setter/同步（参考 AutoDirector / BossHealth 的实现）══════════
        // 游戏原生 HP 组件：actor+336（vtable 在 +0、current 在 +0x10、max 在 +0x18，即 actor+352/360）。
        // 用原生 setter 写 HP，联机时再用 SendMax/SendCurrent/SendBoth 把新值广播给客机 —— 客机无需装 mod。
        private const int HpComponentOffset = 336;
        private const int NetworkComponentOffset = 2528;
        private const long SetMaxRva = 33280720;        // 0x1FBD2D0  (旧 32988832 / 0x1F75EA0)
        private const long SetCurrentRva = 33280708;    // 0x1FBD2C4  (旧 32988848 / 0x1F75EB0)
        private const long SendBothRva = 11031440;      // 0xA85390   (旧 10910976 / 0xA67D00)
        private const long SendMaxRva = 11031808;       // 0xA85500   (旧 10911344 / 0xA67E70)
        private const long SendCurrentRva = 11032176;   // 0xA85670   (旧 10911712 / 0xA67FE0)
        private const long SessionModeSlotRva = 130366736;
        private const long TransportSlotRva = 130366744;
        private const long PartyIdentityManagerSlotRva = 130324072;
        private const long MemberSlotResolverRva = 7133968;
        private const long LobbyOwnerImportThunkRva = 77261040;
        private const long LocalMemberRva = 2494800;
        private const int LocalOnlineStateOffset = 445672;
        private const int LocalMemberKeyTableOffset = 444456;
        private const int MemberStride = 88;
        private const int OfflineBankOffset = 114984;
        private const int OnlineBankOffset = 115336;
        private const int EntityIdStringOffset = 40;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void HpValueFn(IntPtr component, ulong value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void HpOneFn(IntPtr component);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool MemberSlotFn(uint memberKey, out int slot);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int LocalMemberFn(IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int LobbyOwnerFn(IntPtr lobby, IntPtr ownerOutput);

        private HpValueFn _setMaxFn, _setCurrentFn, _sendBothFn, _sendMaxFn;
        private HpOneFn _sendCurrentFn;
        private MemberSlotFn _memberSlotFn;
        private LocalMemberFn _localMemberFn;
        private IHook<LobbyOwnerFn> _lobbyOwnerHook;
        private volatile string _ownerEntityId;
        private readonly System.Collections.Generic.Dictionary<long, (ulong Current, ulong Max)> _initHp
            = new System.Collections.Generic.Dictionary<long, (ulong Current, ulong Max)>();
        private readonly System.Collections.Generic.Dictionary<long, (ulong Current, ulong Max)> _scaledHp
            = new System.Collections.Generic.Dictionary<long, (ulong Current, ulong Max)>();
        private readonly System.Collections.Generic.HashSet<IntPtr> _hpWaitLogged = new System.Collections.Generic.HashSet<IntPtr>();
        private readonly System.Collections.Generic.Dictionary<long, (ulong Max, ulong Cur, long Due, int Left)> _pendingSend = new System.Collections.Generic.Dictionary<long, (ulong Max, ulong Cur, long Due, int Left)>();
        private readonly System.Collections.Generic.HashSet<long> _restoredActors = new System.Collections.Generic.HashSet<long>(); // 死亡还原过的 boss：不再重新缩放
        private readonly System.Collections.Generic.HashSet<IntPtr> _hpDiagLogged = new System.Collections.Generic.HashSet<IntPtr>();
        private int _hpInitLogCount;

        private void HpDiagOnce(long actor, string reason)
        {
            bool log = false;
            lock (_lock)
            {
                // 每任务最多 50 条，避免大量文件写入拖慢游戏线程
                if (_hpDiagLogged.Count < 50 && _hpDiagLogged.Add((IntPtr)actor)) log = true;
            }
            if (log) Log("HP_SCALE_SKIP | actor=0x" + actor.ToString("X") + " | " + reason);
        }

        private void InitHostProbe()
        {
            if (_lobbyOwnerHook != null || _hooks == null) return;
            try
            {
                _setMaxFn = CanHookAt(SetMaxRva, "SetMax") ? Marshal.GetDelegateForFunctionPointer<HpValueFn>(new IntPtr(_base + SetMaxRva)) : null;
                _setCurrentFn = CanHookAt(SetCurrentRva, "SetCurrent") ? Marshal.GetDelegateForFunctionPointer<HpValueFn>(new IntPtr(_base + SetCurrentRva)) : null;
                _sendBothFn = CanHookAt(SendBothRva, "SendBoth") ? Marshal.GetDelegateForFunctionPointer<HpValueFn>(new IntPtr(_base + SendBothRva)) : null;
                _sendMaxFn = CanHookAt(SendMaxRva, "SendMax") ? Marshal.GetDelegateForFunctionPointer<HpValueFn>(new IntPtr(_base + SendMaxRva)) : null;
                _sendCurrentFn = CanHookAt(SendCurrentRva, "SendCurrent") ? Marshal.GetDelegateForFunctionPointer<HpOneFn>(new IntPtr(_base + SendCurrentRva)) : null;
                _memberSlotFn = CanHookAt(MemberSlotResolverRva, "MemberSlot") ? Marshal.GetDelegateForFunctionPointer<MemberSlotFn>(new IntPtr(_base + MemberSlotResolverRva)) : null;
                _localMemberFn = CanHookAt(LocalMemberRva, "LocalMember") ? Marshal.GetDelegateForFunctionPointer<LocalMemberFn>(new IntPtr(_base + LocalMemberRva)) : null;
                if (CanHookAt(LobbyOwnerImportThunkRva, "LOBBY_OWNER"))
                {
                    _lobbyOwnerHook = _hooks.CreateHook<LobbyOwnerFn>(OnLobbyOwner, _base + LobbyOwnerImportThunkRva);
                    _lobbyOwnerHook.Activate();
                    Log("HOST probe attached (native setter/sender resolved)");
                }
                else Log("LOBBY_OWNER 未挂载 → 联机房主诊断失效（其余功能不受影响）");
            }
            catch (Exception ex) { Log("HOST probe failed: " + ex.Message); }
        }

        private int OnLobbyOwner(IntPtr lobby, IntPtr ownerOutput)
        {
            int r = 0;
            try { r = _lobbyOwnerHook.OriginalFunction(lobby, ownerOutput); } catch { }
            try
            {
                if (r >= 0 && ownerOutput != IntPtr.Zero)
                {
                    long p1 = ReadPtr64(ownerOutput.ToInt64());
                    if (p1 != 0)
                    {
                        long p2 = ReadPtr64(p1);
                        if (p2 != 0)
                        {
                            var sb = new System.Text.StringBuilder();
                            for (int i = 0; i < 512; i++)
                            {
                                byte[] b = ReadMem(p2 + i, 1);
                                if (b == null || b[0] == 0) break;
                                sb.Append((char)b[0]);
                            }
                            if (sb.Length > 0) _ownerEntityId = sb.ToString();
                        }
                    }
                }
            }
            catch { }
            return r;
        }

        private bool? GetOnlineStatus()
        {
            try
            {
                long p = ReadPtr64(_base + SessionModeSlotRva);
                if (p == 0) return false; // 没有会话对象 = 单机（按离线处理，保证单机血量缩放生效）
                int mode = (int)ReadU32At(p + 4);
                // 大厅/匹配切换等状态下 mode 可能瞬时无效：按离线处理，避免血量缩放被误跳过
                if (mode < 0 || mode > 3) return false;
                return mode == 3;
            }
            catch { return false; } // 读失败也按离线处理（单机缩放优先）
        }

        private bool IsHostSession()
        {
            if (_forceHost) return true; // 手动强制房主（房主转让后 lobby owner 不刷新时用）
            bool? online = GetOnlineStatus();
            if (!online.HasValue) return false;      // 状态未知：保守不动
            if (online.Value == false) return true;  // 离线 = 房主
            string owner = _ownerEntityId;
            if (string.IsNullOrEmpty(owner)) return false;
            string local;
            return TryReadLocalEntityId(out local) && string.Equals(owner, local, StringComparison.Ordinal);
        }

        private bool TryReadLocalEntityId(out string value)
        {
            value = null;
            try
            {
                long pim = ReadPtr64(_base + PartyIdentityManagerSlotRva);
                if (pim == 0) return false;
                byte[] ob = ReadMem(pim + LocalOnlineStateOffset, 1);
                if (ob == null || ob[0] > 1) return false;
                byte online = ob[0];
                uint key = ReadU32At(pim + LocalMemberKeyTableOffset + online * 4);
                int slot;
                if (_memberSlotFn == null || !_memberSlotFn(key, out slot)) return false;
                if (slot < 0 || slot >= 4) return false;
                long addr = pim + (online == 0 ? OfflineBankOffset : OnlineBankOffset) + slot * MemberStride + EntityIdStringOffset;
                return TryReadNativeString(addr, out value);
            }
            catch { return false; }
        }

        private bool TryReadNativeString(long address, out string value)
        {
            value = null;
            byte[] buf = ReadMem(address, 32);
            if (buf == null) return false;
            ulong len = BitConverter.ToUInt64(buf, 16);
            ulong cap = BitConverter.ToUInt64(buf, 24);
            if (len == 0 || len > 512 || cap < len || cap > 65536) return false;
            long ptr = cap < 16 ? address : BitConverter.ToInt64(buf, 0);
            if (ptr == 0) return false;
            byte[] s = ReadMem(ptr, (int)len + 1);
            if (s == null || s[s.Length - 1] != 0) return false;
            value = System.Text.Encoding.UTF8.GetString(s, 0, s.Length - 1);
            if (string.IsNullOrEmpty(value)) return false;
            return value.IndexOfAny(new[] { '\0', '\r', '\n' }) < 0;
        }

        private bool NetworkReady(long actor, out bool online) { return NetworkReady(actor, NetworkComponentOffset, out online); }

        // netOffset：普通 boss = 2528(NetworkComponentOffset)，Zero 试炼球 = 1848(ZeroOrbNetOffset)
        private bool NetworkReady(long actor, long netOffset, out bool online)
        {
            online = false;
            try
            {
                long sp = ReadPtr64(_base + SessionModeSlotRva);
                if (sp == 0) return false;
                int mode = (int)ReadU32At(sp + 4);
                if (mode < 0 || mode > 3) return false;
                if (mode != 3) return true;
                online = true;
                long nc = actor + netOffset;
                long p = ReadPtr64(nc + 8);
                if (p == 0 || ReadPtr64(p) != actor) return false;
                byte[] ser = ReadMem(nc + 16, 8);
                if (ser == null || BitConverter.ToUInt64(ser, 0) == ulong.MaxValue) return false;
                int slot = (int)ReadU32At(nc + 24);
                if (slot < 0 || _localMemberFn == null || _localMemberFn(new IntPtr(sp)) != slot) return false;
                long t1 = ReadPtr64(_base + TransportSlotRva);
                if (t1 == 0) return false;
                long t2 = ReadPtr64(t1 + 56);
                if (t2 == 0) return false;
                long t3 = ReadPtr64(t2);
                if (t3 == 0) return false;
                return ReadPtr64(t3 + 128) != 0;
            }
            catch { return false; }
        }

        private long ReadPtr64(long addr)
        {
            byte[] b = ReadMem(addr, 8);
            return (b == null || b.Length < 8) ? 0 : BitConverter.ToInt64(b, 0);
        }
        private uint ReadU32At(long addr)
        {
            byte[] b = ReadMem(addr, 4);
            return (b == null || b.Length < 4) ? 0 : BitConverter.ToUInt32(b, 0);
        }

        private void InitEnemyBuffHook()
        {
            if (_buffHooked || _hooks == null) return;
            try
            {
                _applyBuffFn = CanHookAt(ApplyBuffRva, "ApplyBuff")
                    ? Marshal.GetDelegateForFunctionPointer<ApplyBuffFn>(new IntPtr(_base + ApplyBuffRva))
                    : null;
                if (!CanHookAt(EnemyUpdateRva, "ENEMYBUFF"))
                {
                    Log("ENEMYBUFF 未挂载 → 血量实时缩放 + 攻击UP Buff 失效（伤害/昏厥/黄条等站点补丁不受影响）");
                    return;
                }
                _enemyUpdateHook = _hooks.CreateHook<EnemyUpdateFn>(OnEnemyUpdate, _base + EnemyUpdateRva);
                _enemyUpdateHook.Activate();
                _buffHooked = true;
                Log("ENEMYBUFF hook at 0x" + (_base + EnemyUpdateRva).ToString("X"));
            }
            catch (Exception ex) { Log("ENEMYBUFF hook failed: " + ex.Message); }
        }

        private void OnEnemyUpdate(IntPtr manager, float delta)
        {
            try { FlushPendingSends(); } catch { }
            try { FlushOrbBroadcast(); } catch { }
            try { CleanupStaleHpRecords(); } catch { }
            try { TryZeroSwordsForEnemy(manager); } catch { }   // 同上：三剑血量由本 mod 实现
            try { CheckBossDeathRestore(); } catch { }
            try { TryScaleHealthNow(manager); } catch { }
            try { TryApplyAtkBuff(manager); } catch { }
            try { _enemyUpdateHook.OriginalFunction(manager, delta); } catch { }
        }

        // 变身/销毁后清理旧实体记录（vtable 不在白名单 = 实体已销毁或内存被复用），避免残留记录干扰结算
        private void CleanupStaleHpRecords()
        {
            if (_scaledHp.Count == 0 && _initHp.Count == 0) return;
            System.Collections.Generic.List<long> stale = null;
            lock (_lock)
            {
                foreach (var kv in _scaledHp) if (!IsValidEnemyActor(kv.Key)) { stale ??= new System.Collections.Generic.List<long>(); stale.Add(kv.Key); }
                foreach (var kv in _initHp) if (!IsValidEnemyActor(kv.Key)) { stale ??= new System.Collections.Generic.List<long>(); stale.Add(kv.Key); }
                if (stale != null)
                {
                    foreach (var a in stale)
                    {
                        _scaledHp.Remove(a);
                        _scaledActors.Remove((IntPtr)a);
                        _initHp.Remove(a);
                    }
                }
            }
            if (stale != null)
            {
                var vtDesc = new System.Text.StringBuilder();
                foreach (var a in stale)
                {
                    try { long vt = ReadPtr64(a); vtDesc.Append(" 0x" + (vt - _base).ToString("X")); } catch { }
                }
                Log("HP_STALE_CLEAN | " + stale.Count + " 个旧实体记录已清理（变身/销毁） vt:" + vtDesc);
            }
        }

        // 特殊 boss 类型（会变身的那只）：变身前 / 变身后的 vtable 标识。
        // 2.1.1 实测：第一形态 0x6259730、变身后 0x625A0F0（旧版 0x61845B8 / 0x6184F58，2.1.1 已失效）。
        private static readonly System.Collections.Generic.HashSet<long> SpecialBossVtables = new System.Collections.Generic.HashSet<long> { 0x6259730, 0x625A0F0 };

        // 联机时不为这些 boss 广播血量。
        // 2.1.1 实测第二形态 0x625A0F0 广播会 0xC0000005 崩进程，所以禁掉第二形态的广播。
        // 第二形态本身仍然缩放（保持难度），只是不广播 —— 队友血条不同步，但不崩、不卡动画。
        private static readonly System.Collections.Generic.HashSet<long> NoBroadcastBossVtables = new System.Collections.Generic.HashSet<long> { 0x625A0F0 };
        // 变身 boss 的第二形态：不跳过缩放（保持血量难度），仅靠 NoBroadcastBossVtables 挡住广播。
        // 留空表示「第二形态照常缩放」；如果哪天需要对第二形态单独做特殊处理，再把 vtable 加回来。
        private static readonly System.Collections.Generic.HashSet<long> SecondFormBossVtables = new System.Collections.Generic.HashSet<long> { };

        private bool IsNoBroadcastBoss(long actorVt)
        {
            try { return NoBroadcastBossVtables.Contains(actorVt - _base); } catch { return false; }
        }

        private bool IsSpecialBoss(long actorVt)
        {
            try { return SpecialBossVtables.Contains(actorVt - _base); } catch { return false; }
        }

        private bool IsValidEnemyActor(long actor)
        {
            try
            {
                long vt = ReadPtr64(actor);
                if (vt == 0) return false;
                return EnemyMgrVtables.ContainsKey(vt - _base);
            }
            catch { return false; }
        }

        // 结算保护：boss 血量归零（死亡）时把血量还原成原版值，避免结算统计被超大血量影响
        private void CheckBossDeathRestore()
        {
            if (_scaledHp.Count == 0) return;
            var deaths = new System.Collections.Generic.List<long>();
            lock (_lock)
            {
                foreach (var kv in _scaledHp)
                {
                    long actor = kv.Key;
                    byte[] now = ReadMem(actor + HpOffset, 16);
                    if (now == null) { deaths.Add(actor); continue; }
                    ulong cur = BitConverter.ToUInt64(now, 0);
                    if (cur == 0) deaths.Add(actor);
                }
            }
            foreach (var actor in deaths) RestoreDeadActor(actor);
        }

        private void RestoreDeadActor(long actor)
        {
            lock (_lock) { if (_restoredActors.Contains(actor)) return; }
            try
            {
                (ulong Current, ulong Max) init;
                bool hasInit;
                lock (_lock) { hasInit = _initHp.TryGetValue(actor, out init); }

                // 先验证 actor 内存仍有效：被回收的 actor 调原生函数会访问冲突崩游戏（0xc0000005）
                byte[] now = hasInit ? ReadMem(actor + HpOffset, 16) : null;
                if (now == null)
                {
                    lock (_lock) { _scaledHp.Remove(actor); _scaledActors.Remove((IntPtr)actor); _pendingSend.Remove(actor); _restoredActors.Add(actor); }
                    if (hasInit) Log("HP_DEATH_RESTORE_SKIP | actor=0x" + actor.ToString("X") + "（actor 已回收，跳过原生调用）");
                    return;
                }

                ulong nowCur = BitConverter.ToUInt64(now, 0);
                ulong nowMax = BitConverter.ToUInt64(now, 8);
                long hpComp = actor + HpComponentOffset;
                // 只还原最大血量（结算按它算）；当前血量不碰，交给游戏自己的死亡流程
                if (_setMaxFn != null) _setMaxFn(new IntPtr(hpComp), init.Max);
                try
                {
                    long netComp = ReadPtr64(actor + NetworkComponentOffset);
                    if (netComp != 0 && _sendMaxFn != null) _sendMaxFn(new IntPtr(netComp), init.Max);
                }
                catch { }
                lock (_lock) { _scaledHp.Remove(actor); _scaledActors.Remove((IntPtr)actor); _pendingSend.Remove(actor); _restoredActors.Add(actor); }
                Log("HP_DEATH_RESTORE | actor=0x" + actor.ToString("X") + " | " + nowCur + "/" + nowMax + " -> max " + init.Max + "（结算保护：只还原最大血量）");
            }
            catch { }
        }

        // 延迟广播：在游戏线程（敌人 Update hook）里按时发送血量，避免联机加载同步阶段发太早
        private void FlushPendingSends()
        {
            if (_noLinkBroadcast) { lock (_lock) { if (_pendingSend.Count > 0) _pendingSend.Clear(); } return; }
            if (_pendingSend.Count == 0) return;
            var ready = new System.Collections.Generic.List<(long Actor, ulong Max, ulong Cur, int Left)>();
            lock (_lock)
            {
                if (_pendingSend.Count == 0) return;
                long now = Environment.TickCount64;
                var done = new System.Collections.Generic.List<long>();
                var resched = new System.Collections.Generic.List<long>();
                foreach (var kv in _pendingSend)
                {
                    if (now < kv.Value.Due) continue;
                    if (!_scaledActors.Contains((IntPtr)kv.Key)) { done.Add(kv.Key); continue; }
                    ready.Add((kv.Key, kv.Value.Max, kv.Value.Cur, kv.Value.Left));
                    if (kv.Value.Left > 1) resched.Add(kv.Key); else done.Add(kv.Key);
                }
                foreach (var k in done) _pendingSend.Remove(k);
                foreach (var k in resched)
                {
                    var v = _pendingSend[k];
                    _pendingSend[k] = (v.Max, v.Cur, Environment.TickCount64 + 1500, v.Left - 1);
                }
            }
            foreach (var r in ready)
            {
                try
                {
                    // 发送前再验一次实体：变身/死亡时 actor 可能已被销毁，用失效指针调原生 setter 会卡死
                    if (!IsValidEnemyActor(r.Actor)) { Log("HP_BROADCAST_SKIP | actor=0x" + r.Actor.ToString("X") + " 实体已失效"); continue; }
                    long netComp = ReadPtr64(r.Actor + NetworkComponentOffset);
                    if (netComp == 0) { Log("HP_BROADCAST_SKIP | actor=0x" + r.Actor.ToString("X") + " 网络组件为空"); continue; }
                    // 【加强校验】网络组件的 vtable 必须落在游戏模块的合法数据区，
                    // 否则说明组件已被释放/重建（变身瞬间最常见），此时调 Send* 必崩。
                    long netVtRel = ReadPtr64(netComp) - _base;
                    if (netVtRel <= 0x1000000 || netVtRel >= 0x8000000)
                    {
                        Log("HP_BROADCAST_SKIP | actor=0x" + r.Actor.ToString("X") + " netComp vtable 无效 rva=0x" + netVtRel.ToString("X") + "（疑似变身/销毁）");
                        continue;
                    }
                    // 永远拆成 SendMax + SendCurrent，不再用 SendBoth：
                    // SendBoth 内部会自己再读一次 actor 的 current/max，变身瞬间那一次读可能踩到已换掉的实体。
                    if (_sendMaxFn == null || _sendCurrentFn == null) continue;   // 原生地址失效时不调用，避免崩游戏
                    _sendMaxFn(new IntPtr(netComp), r.Max);
                    _sendCurrentFn(new IntPtr(netComp));
                    Log("HP_BROADCAST | actor=0x" + r.Actor.ToString("X") + " " + r.Cur + "/" + r.Max + " (第 " + (4 - r.Left) + "/3 次)");
                }
                catch { }
            }
        }

        // ══════════ Zero 任务（407321）三剑血量：参考 gbfr.zerolucifer 的实现 ══════════
        // 三剑实体位置：路西法 actor + 15032 + i*24（i=0..2）；剑 HP 组件偏移 336，网络组件偏移 2528。
        private readonly System.Collections.Generic.HashSet<long> _unknownVtLogged = new System.Collections.Generic.HashSet<long>();
        private bool _zeroSwordParamLogged;   // 试炼三剑参数写入日志只打一次
        private readonly System.Collections.Generic.Dictionary<long, long> _pendingOrbBroadcast = new System.Collections.Generic.Dictionary<long, long>();   // 球 actor -> 网络偏移（待广播）
        private readonly System.Collections.Generic.HashSet<long> _zeroEndSwordDone = new System.Collections.Generic.HashSet<long>();
        private readonly System.Collections.Generic.HashSet<long> _zeroTrialSwordDone = new System.Collections.Generic.HashSet<long>();
        private const long ZeroBossVtRva = 94341016;   // 路西法 EM7700
        private const long ZeroSwordHpVtRva = 96535064; // 剑 HP 组件 vtable
        private const long ZeroSwordActorVtRva = 96533152; // 试炼三剑 actor 的 vtable（0x5C0FAA0，日志实测）
        // 试炼球（水晶）初始化钩子：RVA 57034688 / 57035712，写 actor+2064 初始化参数
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void CrystalFn(IntPtr actor);
        private IHook<CrystalFn> _crystalHook;
        private IHook<CrystalFn> _crystalResetHook;
        private const long ZeroOrbVtRva = 98676592;       // 球 vtable
        private const long ZeroOrbHpVtRva = 98677464;     // 球 HP 组件 vtable
        private const long ZeroOrbNetOffset = 1848;       // 球的网络组件偏移（剑是 2528）
        // 从 RuntimeConfig 取 Zero 试炼血量（万 × 10000 = 实际值）
        private ulong ZeroOrbHpValue() { double v = _rt == null ? 200 : _rt.ZeroOrbHpW; if (!double.IsFinite(v) || v <= 0) v = 3500; return (ulong)Math.Round(v * 10000.0); }
        private ulong[] ZeroTrialSwordValues()
        {
            double[] w = { _rt == null ? 7000 : _rt.ZeroSwordAW, _rt == null ? 11000 : _rt.ZeroSwordBW, _rt == null ? 9000 : _rt.ZeroSwordCW };
            var a = new ulong[3];
            for (int i = 0; i < 3; i++) { double v = w[i]; if (!double.IsFinite(v) || v <= 0) v = 10000; a[i] = (ulong)Math.Round(v * 10000.0); }
            if (_rt != null && _rt.ZeroSwordRandom) ShuffleArray(a);
            return a;
        }
        private ulong[] ZeroEndSwordValues()
        {
            double[] w = { _rt == null ? 24500 : _rt.ZeroEndSwordAW, _rt == null ? 38500 : _rt.ZeroEndSwordBW, _rt == null ? 31500 : _rt.ZeroEndSwordCW };
            var a = new ulong[3];
            for (int i = 0; i < 3; i++) { double v = w[i]; if (!double.IsFinite(v) || v <= 0) v = 20000; a[i] = (ulong)Math.Round(v * 10000.0); }
            return a;
        }
        private static void ShuffleArray(ulong[] a)
        {
            for (int i = a.Length - 1; i > 0; i--) { int j = _rng.Next(i + 1); ulong t = a[i]; a[i] = a[j]; a[j] = t; }
        }
        private static readonly Random _rng = new Random();

        private void InitCrystalHook()
        {
            if (_crystalHook != null || _hooks == null) return;
            try
            {
                if (!CanHookAt(57034688, "ZERO_ORB_START") || !CanHookAt(57035712, "ZERO_ORB_RESET"))
                {
                    Log("ZERO_ORB 未挂载 → Zero 试炼球血量覆盖失效（其余功能不受影响）");
                    return;
                }
                _crystalHook = _hooks.CreateHook<CrystalFn>(OnCrystalStart, _base + 57034688);
                _crystalHook.Activate();
                _crystalResetHook = _hooks.CreateHook<CrystalFn>(OnCrystalReset, _base + 57035712);
                _crystalResetHook.Activate();
                Log("ZERO_ORB hook activated (start=0x3664A00 reset=0x3664E00)");
            }
            catch (Exception ex) { Log("ZERO_ORB hook failed: " + ex.Message); }
        }

        private void OnCrystalStart(IntPtr actor)
        {
            try { PrepareCrystal(actor); } catch { }
            try { _crystalHook.OriginalFunction(actor); } catch { }
            // 不再对球广播血量包（ZeroLucifer 也只写参数+日志）：
            // 给球的网络组件发错误的包会破坏它的网络同步，导致队友那边看不到球（2026-11-24 实测）。
            try { LogCrystalHp(actor); } catch { }
        }

        private void OnCrystalReset(IntPtr actor)
        {
            try { PrepareCrystal(actor); } catch { }
            try { _crystalResetHook.OriginalFunction(actor); } catch { }
            try { LogCrystalHp(actor); } catch { }
        }

        private bool PrepareCrystal(IntPtr actor)
        {
            if (!_masterEnabled) return false;
            if (_rt != null && !_rt.ZeroOrbOverride) return false;   // 对照开关：完全不动球
            if (ReadQuestId() != 0x00407321) return false;
            // 只房主处理：客机本地写球参数会破坏从房主同步来的球状态（队友装 mod 时球会出 bug）
            try { if (GetOnlineStatus() == true && !IsHostSession()) return false; } catch { }
            long p = actor.ToInt64();
            if (p <= 0x10000) return false;
            long vt = ReadPtr64(p);
            if (vt != _base + ZeroOrbVtRva)
            {
                // 诊断：连战任务后再进 Zero 时这里曾直接返回、导致整场没有球处理（2026-11-24）
                Log("ZERO_ORB_SKIP | actor=0x" + p.ToString("X") + " | vt=0x" + (vt >= _base ? (vt - _base).ToString("X") : "OUTSIDE") + " (want 0x" + ZeroOrbVtRva.ToString("X") + ")");
                return false;
            }
            ulong orbHp = ZeroOrbHpValue();
            if (!WriteMem(p + 2064, BitConverter.GetBytes(orbHp))) return false;
            Log("ZERO_ORB_PREP | actor=0x" + p.ToString("X") + " | target=" + orbHp);
            return true;
        }

        private void LogCrystalHp(IntPtr actor)
        {
            long p = actor.ToInt64();
            if (ReadPtr64(p + HpComponentOffset) != _base + ZeroOrbHpVtRva) return;
            if (!TryReadActorHp(p, out ulong cur, out ulong max)) { Log("ZERO_ORB_RAW | actor=0x" + p.ToString("X") + " | HP 组件读取失败"); return; }
            Log("ZERO_ORB_RAW | actor=0x" + p.ToString("X") + " | " + cur + "/" + max);
            // 合理性检查：实体初始化前读到的可能是未初始化垃圾（曾见 1.1e16），绝不能当成血量处理
            if (max == 0 || max > 10_000_000_000UL || cur > max) return;
            // 只排队"活着的球"：current==0 表示它被打爆/正在重置，这时候广播 0 血会让客机把球显示成已摧毁（后续波看不到球的根因）
            if (cur > 0) { try { lock (_lock) { _pendingOrbBroadcast[p] = ZeroOrbNetOffset; } } catch { } }
            Log("ZERO_ORB_HP | actor=0x" + p.ToString("X") + " | " + cur + "/" + max);
        }


        private bool TryReadEntityHandle(long handle, out long actorPtr)
        {
            actorPtr = 0;
            try
            {
                byte[] b = ReadMem(handle, 24);
                if (b == null || b.Length < 24) return false;
                uint index = BitConverter.ToUInt32(b, 0);
                long ent = BitConverter.ToInt64(b, 8);
                ulong serial = BitConverter.ToUInt64(b, 16);
                if (index == 0 || index > 65536 || ent <= 0x10000 || serial == 0) return false;
                byte[] ei = ReadMem(ent + 56, 4);
                byte[] e64 = ReadMem(ent + 64, 8);
                byte[] e72 = ReadMem(ent + 72, 8);
                byte[] e112 = ReadMem(ent + 112, 8);
                if (ei == null || e64 == null || e72 == null || e112 == null) return false;
                if (BitConverter.ToUInt32(ei, 0) != index) return false;
                if (BitConverter.ToInt64(e64, 0) != ent) return false;
                if (BitConverter.ToUInt64(e72, 0) != serial) return false;
                actorPtr = BitConverter.ToInt64(e112, 0);
                return actorPtr > 0x10000;
            }
            catch { return false; }
        }

        private bool TryReadActorHp(long actor, out ulong cur, out ulong max)
        {
            cur = 0; max = 0;
            try
            {
                byte[] b = ReadMem(actor + HpOffset, 16);
                if (b == null || b.Length < 16) return false;
                cur = BitConverter.ToUInt64(b, 0);
                max = BitConverter.ToUInt64(b, 8);
                return max > 0;
            }
            catch { return false; }
        }

        private void ApplyZeroSwords(long actor, bool endPhase)
        {
            var done = endPhase ? _zeroEndSwordDone : _zeroTrialSwordDone;
            ulong[] targets = endPhase ? ZeroEndSwordValues() : ZeroTrialSwordValues();
            var order = new int[] { 0, 1, 2 };
            var rnd = new Random();
            for (int k = 2; k > 0; k--) { int j = rnd.Next(k + 1); int t = order[k]; order[k] = order[j]; order[j] = t; }
            for (int i = 0; i < 3; i++)
            {
                if (!TryReadEntityHandle(actor + 15032 + i * 24, out long swordActor)) continue;
                if (swordActor <= 0x10000) continue;
                lock (_lock) { if (done.Contains(swordActor)) continue; }
                if (ReadPtr64(swordActor + HpComponentOffset) != _base + ZeroSwordHpVtRva) continue;
                if (!TryReadActorHp(swordActor, out ulong cur, out ulong max)) continue;
                // 合理性检查：100 亿以上视为未初始化垃圾（曾见 1.1e16），跳过不缩放
                if (cur == 0 || max == 0 || max > 10_000_000_000UL || cur > max) continue;
                ulong newMax = targets[order[i]];
                ulong newCur = (ulong)((UInt128)cur * newMax / max);
                if (newCur == 0) newCur = 1;
                long hpComp = swordActor + HpComponentOffset;
                try
                {
                    if (_setMaxFn != null) _setMaxFn(new IntPtr(hpComp), newMax);
                    if (_setCurrentFn != null) _setCurrentFn(new IntPtr(hpComp), newCur);
                    long netComp = ReadPtr64(swordActor + NetworkComponentOffset);
                    if (netComp != 0 && _sendBothFn != null) _sendBothFn(new IntPtr(netComp), newMax);
                }
                catch { }
                lock (_lock) { done.Add(swordActor); }
                Log("ZERO_SWORD_HP | " + (endPhase ? "终焉" : "试炼") + " | slot=" + i + " | " + cur + "/" + max + " -> " + newCur + "/" + newMax);
            }
        }

        private void TryZeroSwordsForEnemy(IntPtr manager)
        {
            if (!_masterEnabled) return;
            if (_rt != null && !_rt.ZeroSwordOverride) return;
            long m = manager.ToInt64();
            if (m == 0) return;
            if (ReadQuestId() != 0x00407321) return;
            // 只房主处理：客机写初始化参数同样会干扰网络同步
            try { if (GetOnlineStatus() == true && !IsHostSession()) return; } catch { }
            long actor = m - BuffMgrOffset;
            long vt = ReadPtr64(actor);
            if (vt == 0) return;
            // 只处理路西法本体：试炼三剑血量是写「初始化参数」让游戏自己设（照抄 ZeroLucifer 的 RunSwords）
            if (vt - _base != ZeroBossVtRva) return;

            // 试炼三剑参数：actor+15120，12 字节 = 3 × uint32（真实血量，不是"万"）
            ulong[] swVals = ZeroTrialSwordValues();
            byte[] buf = new byte[12];
            BitConverter.GetBytes((uint)swVals[0]).CopyTo(buf, 0);
            BitConverter.GetBytes((uint)swVals[1]).CopyTo(buf, 4);
            BitConverter.GetBytes((uint)swVals[2]).CopyTo(buf, 8);
            if (WriteMem(actor + 15120, buf))
            {
                if (!_zeroSwordParamLogged)
                {
                    _zeroSwordParamLogged = true;
                    Log("ZERO_SWORD_PARAM | actor=0x" + actor.ToString("X") + " | " + swVals[0] + "/" + swVals[1] + "/" + swVals[2] + "（写初始化参数，游戏自己设血）");
                }
            }

            // 终焉三剑：和 ZeroLucifer 的 RunEndSwords 一样，直接改剑的 HP 组件
            bool endPhase = false;
            try
            {
                byte[] st = ReadMem(actor + 16597, 1);
                if (st != null && st[0] == 1)
                {
                    if (TryReadActorHp(actor, out ulong c, out ulong mx) && (UInt128)c * 10 <= mx) endPhase = true;
                }
            }
            catch { }
            if (endPhase) ApplyZeroSwords(actor, true);
        }

        private void TryApplyAtkBuff(IntPtr manager)
        {
            if (!_masterEnabled) return;
            if (_taskStartTicks == 0) return;   // 只在任务内挂（任务外 _stunSlotCached 还是默认值，别乱挂）
            long _m0 = manager.ToInt64();
            if (_m0 == 0) return;
            long _a0 = _m0 - BuffMgrOffset;
            // 要挂的两个原生状态（走 boss 的 StatusManager，联机时由房主广播给客机）：
            //   statusId 0   = 攻击 UP（伤害倍率）
            //   statusId 134 = 昏厥 DOWN（昏厥积累百分比；100% 时不挂）
            bool needAtk = _atkBuffMult > 1.001;
            double stunPct = _stunSlotCached;
            bool needStun = Math.Abs(stunPct - 100.0) >= 0.5;
            if (!needAtk && !needStun) return;
            bool doneAtk, doneStun;
            lock (_buffedActors)
            {
                doneAtk = !needAtk || _buffedActors.Contains(_a0);
                doneStun = !needStun || _stunBuffActors.Contains(_a0);
            }
            if (doneAtk && doneStun) return;
            // 联机客机不应用怪物的状态（buff 由主机权威；客机本地改会与主机同步冲突，可能导致卡加载）
            try { if (GetOnlineStatus() == true && !IsHostSession()) return; } catch { }
            long m = manager.ToInt64();
            if (m == 0) return;
            long actor = m - BuffMgrOffset;
            long vtable = ReadPtr64(actor);
            if (vtable == 0) return;
            long rel = vtable - _base;
            // Zero 试炼球是纯血量实体（原地等玩家打爆），不参与任何 buff/倍率逻辑
            if (rel == ZeroOrbVtRva) return;
            long mgrVt;
            if (!EnemyMgrVtables.TryGetValue(rel, out mgrVt)) return;
            if (ReadPtr64(m) != _base + mgrVt) return;
            long p5 = ReadPtr64(m + 8);
            if (p5 == 0 || ReadPtr64(p5) != actor) return;
            long p7 = ReadPtr64(actor + 40);
            if (p7 == 0) return;
            long p8 = ReadPtr64(p7 + 24);
            if (p8 == 0) return;
            long handle = p8 + 56;
            uint idx = ReadU32At(handle);
            if (idx == 0 || idx > 65536) return;
            long entity = ReadPtr64(handle + 8);
            if (entity == 0) return;

            if (!doneAtk)
            {
                bool doIt = false;
                lock (_buffedActors) { if (_buffedActors.Add(actor)) doIt = true; }
                if (doIt) ApplyAttackBuff(m, entity);
            }
            if (!doneStun)
            {
                bool doIt = false;
                lock (_buffedActors) { if (_stunBuffActors.Add(actor)) doIt = true; }
                if (doIt) ApplyStunDownBuff(m, entity, stunPct);
            }
        }

        private void ApplyAttackBuff(long manager, long entity)
        {
            ApplyStatusBuff(manager, entity, 0, (float)(_atkBuffMult - 1.0), -1f, "ATK");
        }

        // 昏厥 DOWN（statusId 134）：value = 百分比/100 - 1，例如 70% → -0.3（-30%）
        // 该状态只能压低积累，超过 100% 的配置按 100% 处理（想抬高得走别的状态，这里不做）
        private void ApplyStunDownBuff(long manager, long entity, double pct)
        {
            if (!double.IsFinite(pct) || pct <= 0) return;
            if (pct > 100.0) pct = 100.0;
            double v = pct / 100.0 - 1.0;
            if (Math.Abs(v) < 0.005) return;
            ApplyStatusBuff(manager, entity, 134, (float)v, -1f, "STUN");
        }


        private void ApplyStatusBuff(long manager, long entity, int statusId, float value, float duration, string tag)
        {
            if (_applyBuffFn == null) return;   // 2.1.1.0：原生 ApplyBuff 地址失效时不调用，避免访问冲突崩游戏
            IntPtr val = Marshal.AllocHGlobal(8);
            IntPtr res = Marshal.AllocHGlobal(24);
            try
            {
                byte[] vb = new byte[8];
                BitConverter.GetBytes(value).CopyTo(vb, 0);
                vb[4] = 3;
                Marshal.Copy(vb, 0, val, 8);
                Marshal.Copy(new byte[24], 0, res, 24);
                _applyBuffFn(new IntPtr(manager), res, statusId, new IntPtr(entity), duration, 0, 1, val, val + 8, 1, 0, 1, 0, 1, 1);
                Log(tag + " buff applied | id=" + statusId + " value=" + value + " entity=0x" + entity.ToString("X"));
            }
            catch (Exception ex) { Log(tag + " buff failed: " + ex.Message); }
            finally { Marshal.FreeHGlobal(val); Marshal.FreeHGlobal(res); }
        }

        // ══════════ Boss 出招冷却（运行时压缩冷却组件 remaining）══════════
        // 原理：BOSS 的 AI 冷却组件是一条双向链表（节点：+0x10 hash、+0x14 active、+0x1C remaining(float)、+0x24 flag）。
        // 每个 tick 按 (1/k - 1) 的额外秒数扣减 remaining，等效「冷却流逝速度 × 1/k」：
        //   k = 0.5 → 冷却走两倍速（原 10 秒变 5 秒）；k = 1 → 完全不碰内存；k = 2 → 冷却走半速。
        // 不改指令、不改数据文件，退出任务即停手（remaining 会自己走完）。
        // 缓存表：actor 指针 → 它们的冷却组件管理器地址（manager 在 actor 内的偏移每个 boss 都不同，所以扫到就记住）
        private readonly System.Collections.Generic.Dictionary<long, long> _coolManagers = new System.Collections.Generic.Dictionary<long, long>();
        // 当前任务里见过的敌方 actor（由 Init 记录 HP 的地方顺带登记，只收大型敌人）
        private readonly System.Collections.Generic.HashSet<long> _enemyActors = new System.Collections.Generic.HashSet<long>();
        // 已经打过 COOL_SCAN_MISS 的 actor，避免同一个 actor 每轮刷日志
        private readonly System.Collections.Generic.HashSet<long> _coolScanLogged = new System.Collections.Generic.HashSet<long>();
        // 扫描失败后的退避表：actor → 下次允许再扫的时间（每 100ms 全量扫 actor 内存会明显掉帧）
        private readonly System.Collections.Generic.Dictionary<long, long> _coolNextScan = new System.Collections.Generic.Dictionary<long, long>();
        private double _bossCoolApplied = 1.0;   // 本局生效的倍率（进任务时按档设置，任务结束归 1）
        private long _coolNextTick;              // 下一次扣减的时间点（100ms 节流）
        private long _coolWrites;                // 累计写次数（诊断用）
        private long _coolLastSummary;           // 上次打 COOL_TICK 汇总日志的时间（2 秒一条）

        private ulong ReadU64At(long addr)
        {
            byte[] b = ReadMem(addr, 8);
            return (b == null || b.Length < 8) ? 0UL : BitConverter.ToUInt64(b, 0);
        }

        // 在 actor 对象内存里按结构特征扫出冷却组件管理器（只读，不写）
        private long CoolFindManager(long actor)
        {
            try
            {
                const int Range = 0x4000;
                byte[] buf = ReadMem(actor, Range);
                if (buf == null) return 0;
                int probes = 0;
                for (int off = 0; off + 0x40 <= Range; off += 8)
                {
                    long vt = BitConverter.ToInt64(buf, off);
                    if (vt == 0) continue;
                    long vtRel = vt - _base;
                    if (vtRel < 0x100000 || vtRel > 0x20000000) continue;   // 组件 vtable 必须在模块内
                    long head = BitConverter.ToInt64(buf, off + 24);
                    ulong count = BitConverter.ToUInt64(buf, off + 32);
                    if (head == 0 || count == 0 || count > 256) continue;
                    if (++probes > 64) break;                                 // 探测上限，防扫太久
                    long m = actor + off;
                    // manager+8 → p3 → 必须回指本 actor（照搬 ZeroLucifer 的强校验）
                    long p3 = ReadPtr64(m + 8);
                    if (p3 == 0 || ReadPtr64(p3) != actor) continue;
                    long first = ReadPtr64(head);
                    if (first == 0 || first == head) continue;
                    byte[] node = ReadMem(first, 40);
                    if (node == null) continue;
                    int active = BitConverter.ToInt32(node, 20);
                    float rem = BitConverter.ToSingle(node, 28);
                    byte flag = node[36];
                    if (active != 1 || flag != 1) continue;
                    if (!(rem >= 0f && rem <= 3600f)) continue;
                    return m;
                }
            }
            catch { }
            return 0;
        }

        // 对单个 manager 的链表做一次额外扣减
        private void CoolApply(long manager, double extra)
        {
            long head = ReadPtr64(manager + 24);
            ulong count = ReadU64At(manager + 32);
            if (head == 0 || count == 0 || count > 256) return;
            long node = ReadPtr64(head);
            int guard = 0;
            while (node != 0 && node != head && guard++ < 256)
            {
                byte[] b = ReadMem(node, 40);
                if (b == null) break;
                long next = BitConverter.ToInt64(b, 0);
                int active = BitConverter.ToInt32(b, 20);
                float rem = BitConverter.ToSingle(b, 28);
                byte flag = b[36];
                if (active == 1 && flag == 1 && rem > 0.05f && rem <= 3600f)
                {
                    double nr = rem - extra;
                    if (nr < 0.05) nr = 0.05;
                    if (nr > 3600.0) nr = 3600.0;
                    if (Math.Abs(nr - rem) > 0.0005)
                    {
                        if (WriteMem(node + 28, BitConverter.GetBytes((float)nr))) _coolWrites++;
                    }
                }
                node = next;
            }
        }

        // 每个任务内轮询调用：k = 1 时完全不进内存
        private void CoolTick(double k)
        {
            if (!_masterEnabled) return;
            k = ClampBossCool(k);
            if (Math.Abs(k - 1.0) < 0.001) return;
            long now = Environment.TickCount64;
            if (now < _coolNextTick) return;
            long prev = _coolNextTick == 0 ? now - 100 : _coolNextTick - 100;
            double dt = (now - prev) / 1000.0;
            if (dt < 0.02) dt = 0.02;
            if (dt > 1.0) dt = 1.0;
            _coolNextTick = now + 100;
            double extra = dt * (1.0 / k - 1.0);
            if (Math.Abs(extra) < 1e-4) return;

            long[] actors;
            lock (_lock) { actors = new long[_enemyActors.Count]; _enemyActors.CopyTo(actors); }
            int found = 0;
            foreach (long actor in actors)
            {
                bool valid = IsValidEnemyActor(actor);
                if (!valid) { lock (_lock) { valid = _initHp.ContainsKey(actor); } }   // vtable 字典尚未登记时以 Init 记录为准，别误删
                if (!valid)
                {
                    lock (_lock) { _enemyActors.Remove(actor); _coolManagers.Remove(actor); }
                    continue;
                }
                long m;
                lock (_lock) { _coolManagers.TryGetValue(actor, out m); }
                if (m == 0)
                {
                    // 扫描退避：失败后 5 秒内不再重扫（每 100ms 全量扫 actor 内存会掉帧）
                    long retryAt;
                    lock (_lock) { _coolNextScan.TryGetValue(actor, out retryAt); }
                    if (now < retryAt) continue;
                    m = CoolFindManager(actor);
                    lock (_lock) { _coolNextScan[actor] = now + (m == 0 ? 5000 : 0); }
                    if (m == 0)
                    {
                        lock (_lock)
                        {
                            if (_coolScanLogged.Add(actor))
                                Log("COOL_SCAN_MISS | actor=0x" + actor.ToString("X") + "（暂未找到冷却组件，5 秒后重试）");
                        }
                        continue;
                    }
                    lock (_lock) { _coolManagers[actor] = m; }
                    Log("COOL_MANAGER | actor=0x" + actor.ToString("X") + " manager=0x" + m.ToString("X") + " offActor=0x" + (m - actor).ToString("X"));
                }
                found++;
                try { CoolApply(m, extra); } catch { }
            }
            if (now - _coolLastSummary >= 2000)
            {
                _coolLastSummary = now;
                Log("COOL_TICK | k=" + k.ToString("0.00") + " extra=" + extra.ToString("0.000") + "s actors=" + actors.Length + " managers=" + found + " writes=" + _coolWrites);
            }
        }

        /// <summary>该任务是否启用「无尽掉落改写」：单任务覆盖 > 难度档 > 默认开。</summary>
        private bool GetDropEnabled(uint qid)
        {
            try
            {
                if (qid == 0) return false;
                lock (_questOverrides)
                {
                    if (_questDrop.TryGetValue(qid, out bool d)) return d;
                }
                string seg = qid.ToString("X6").Substring(0, 3);
                switch (seg)
                {
                    case "401": case "402": case "403": return _rt.DropEasy;
                    case "404": case "405": case "406": return _rt.DropHard;
                    case "407": return _rt.DropZakka;
                    case "408": case "409": case "40A": return _rt.DropChaos;
                    case "40B": return _rt.DropEndless;
                }
            }
            catch { }
            return true;
        }

        // ══════════ 单任务覆盖（任务覆盖.json）══════════
        private sealed class QuestOverride
        {
            public string Id { get; set; }
            public double Health { get; set; } = 1.0;
            public double Damage { get; set; } = 1.0;
            public double Stun { get; set; } = 100.0;
            public double StunCooldown { get; set; } = 1.0;
            public double OdRate { get; set; } = 1.0;
            public double BreakDamage { get; set; } = 1.0;
            public double BossCool { get; set; } = 1.0;   // boss 出招冷却倍率（1 = 原版；<1 = 出招更勤；旧配置缺这一项时按 1 处理）
            public bool Drop { get; set; } = true;        // 该任务是否启用「无尽掉落改写」（旧配置缺这一项时按开处理）
        }
        private readonly System.Collections.Generic.Dictionary<uint, bool> _questDrop = new System.Collections.Generic.Dictionary<uint, bool>();
        private readonly System.Collections.Generic.Dictionary<uint, (double Health, double Damage, double Stun, double StunCd, double OdRate, double BreakDamage, double BossCool)> _questOverrides = new System.Collections.Generic.Dictionary<uint, (double Health, double Damage, double Stun, double StunCd, double OdRate, double BreakDamage, double BossCool)>();

        private void LoadQuestOverrides()
        {
            try
            {
                lock (_questOverrides) { _questOverrides.Clear(); }
                string path = Path.Combine(UserDir, "任务覆盖.json");
                if (!File.Exists(path)) { Log("任务覆盖: 未配置"); return; }
                var list = JsonSerializer.Deserialize<System.Collections.Generic.List<QuestOverride>>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (list == null) return;
                foreach (var o in list)
                {
                    if (o == null || string.IsNullOrWhiteSpace(o.Id)) continue;
                    AddOverride(o.Id, o.Health, o.Damage, o.Stun, o.StunCooldown, o.OdRate, o.BreakDamage, o.BossCool, o.Drop);
                }
                Log("任务覆盖: " + _questOverrides.Count + " 条");
            }
            catch (Exception ex) { Log("任务覆盖读取失败: " + ex.Message); }
        }

        private void AddOverride(string idText, double hp, double dmg, double stun, double stunCd, double odRate, double brk, double bossCool, bool drop = true)
        {
            if (string.IsNullOrWhiteSpace(idText)) return;
            string hex = idText.Trim().TrimStart('0', 'x', 'X');
            if (!uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint qid)) return;
            if (hp <= 0) hp = 1.0;
            if (dmg <= 0) dmg = 1.0;
            if (stun <= 0) stun = 100.0;   // 缺省 = 100%（不修改昏厥）
            if (stunCd < 0) stunCd = 1.0; if (stunCd > 5.0) stunCd = 5.0;
            if (odRate < 0.1) odRate = 1.0; if (odRate > 20.0) odRate = 20.0;
            if (brk < 0.1) brk = 1.0; if (brk > 20.0) brk = 20.0;
            // boss 出招冷却倍率：0.05~5（1 = 原版；<=0 视为没配 → 按 1 处理，旧「任务覆盖.json」没有这一列也不受影响）
            if (bossCool <= 0) bossCool = 1.0; if (bossCool < 0.05) bossCool = 0.05; if (bossCool > 5.0) bossCool = 5.0;
            _questOverrides[qid] = (hp, dmg, stun, stunCd, odRate, brk, bossCool);
            lock (_questOverrides) { _questDrop[qid] = drop; }
        }
        // 2.1.1.0（2026-12-04 更新，代码重排）实测：0xB62430。
        //   依据：16 字节入口特征全文件唯一命中 + .pdata 异常表精确条目 0xB62430-0xB625F9。
        //   旧版 2.0.6.0 为 0xB40B20（11799328）。下次游戏更新照旧看日志里的
        //   "Init verify (pre-hook): False" 来判断是否又要挪。
        private const int InitRva = 0xB62430;

        // ── od_rate (code cave hook: rdx += [rcx+0x18] * mult) ──
        // AOB: 80 79 50 00 74 13 48 03 51 18
        private long _odRateAddr;      // address of "48 03 51 18" (add rdx,[rcx+0x18])
        private long _odRateCave;      // allocated code cave
        private double _odRateApplied = 1.0;

        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;

        private void InitOdRate()
        {
            if (_odRateAddr != 0) return;
            try
            {
                long addr = ScanTextForPattern(new byte[] { 0x80, 0x79, 0x50, 0x00, 0x74, 0x13, 0x48, 0x03, 0x51, 0x18 }, 6);
                if (addr != 0) { _odRateAddr = addr; Log("OD rate AOB resolved at 0x" + addr.ToString("X")); }
                else Log("OD rate AOB not found");
            }
            catch (Exception ex) { Log("OD rate AOB failed: " + ex.Message); }
        }

        private void PatchOdRate(double mult)
        {
            if (_odRateAddr == 0) return;
            if (Math.Abs(mult - _odRateApplied) < 0.01) return;
            try
            {
                // cave layout (48 bytes):
                //   push rax
                //   push rdx
                //   mov rax, [rcx+0x18]
                //   imul rdx, rax, imm8? -> use imul rdx, [rcx+0x18] not possible; use:
                //   mov rdx, [rcx+0x18]
                //   imul rdx, rdx, N (imm8)
                //   add rdx, [rcx+0x18] (original) ... wait original adds rdx += mem
                // Better:
                //   push rax
                //   mov rax, [rcx+0x18]
                //   imul rax, rax, N
                //   add rdx, rax
                //   pop rax
                //   jmp back
                int n = (int)Math.Round(mult * 10);
                if (n < 1) n = 1;
                if (n > 500) n = 500;
                // scale: rax * n / 10  -> need division; use imul by n then shr? integer division by 10 via multiply high is complex.
                // simpler: only accept integer multipliers for now
                int nm = (int)Math.Round(mult);
                if (n != nm * 10) { Log("OD rate: only integer multipliers supported"); return; }
                if (nm < 1 || nm > 20) { Log("OD rate: integer 1-20 only"); return; }
                if (_odRateCave == 0)
                {
                    _odRateCave = (long)VirtualAlloc(IntPtr.Zero, (UIntPtr)64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                    if (_odRateCave == 0) { Log("OD rate: VirtualAlloc failed"); return; }
                }
                // build cave bytes
                var cave = new System.Collections.Generic.List<byte>();
                cave.AddRange(new byte[] { 0x50 });                                  // push rax
                cave.AddRange(new byte[] { 0x48, 0x8B, 0x41, 0x18 });               // mov rax,[rcx+0x18]
                cave.AddRange(new byte[] { 0x48, 0x69, 0xC0 });                     // imul rax, rax, imm32
                cave.AddRange(BitConverter.GetBytes(nm));
                cave.AddRange(new byte[] { 0x48, 0x01, 0xC2 });                     // add rdx, rax
                cave.AddRange(new byte[] { 0x58 });                                 // pop rax
                // jmp back: E9 rel32
                long back = _odRateAddr + 5; // after original 5-byte instruction (48 03 51 18 = 4 bytes? check)
                // "48 03 51 18" is 4 bytes
                back = _odRateAddr + 4;
                long jmpFrom = _odRateCave + cave.Count + 5;
                long rel = back - jmpFrom;
                cave.AddRange(new byte[] { 0xE9 });
                cave.AddRange(BitConverter.GetBytes((int)rel));
                // write cave
                if (!WriteProcessMemory(_process, (IntPtr)_odRateCave, cave.ToArray(), cave.Count, out int cw) || cw != cave.Count)
                {
                    Log("OD rate: cave write failed");
                    return;
                }
                // patch original: E9 rel32 to cave (5 bytes; original 4 bytes + 1 nop)
                byte[] patch = new byte[5];
                patch[0] = 0xE9;
                long rel2 = _odRateCave - (_odRateAddr + 5);
                BitConverter.GetBytes((int)rel2).CopyTo(patch, 1);
                    // original is 4 bytes, we need 5 -> read original byte at addr+4 (executed after, safe to overwrite with nop if not jumped into)
                byte[] orig5 = new byte[5];
                ReadProcessMemory(_process, (IntPtr)_odRateAddr, orig5, 5, out _);
                // replace 5 bytes: E9 + rel32 (cave returns to addr+4 in cave's jmp)
                uint old;
                VirtualProtect((IntPtr)_odRateAddr, (UIntPtr)5, PAGE_EXECUTE_READWRITE, out old);
                WriteProcessMemory(_process, (IntPtr)_odRateAddr, patch, 5, out int w);
                VirtualProtect((IntPtr)_odRateAddr, (UIntPtr)5, old, out _);
                if (w == 5)
                {
                    _odRateApplied = nm;
                    Log("OD rate hooked x" + nm);
                }
                else Log("OD rate patch write failed");
            }
            catch (Exception ex) { Log("OD rate hook failed: " + ex.Message); }
        }
        private const int QuestSlotRva = 131438288;   // 0x7D596D0（2.1.1；2.0.6 是 130366768 / 0x7C53D30）
        private const int QuestIdOffset = 3528;
        private const int ForceWindowMs = 10000;
        private const int HotkeyVk = 0x71; // F2
        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;
        private const string PickerWindowTitle = "碧蓝幻想 Relink - 强度修改器";
        private const int HpOffset = 352;

        private static readonly string UserDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GBFRQuestSwitcher");
        private static readonly string UserConfigPath = Path.Combine(UserDir, "Config.json");

        private static readonly byte[] InitExpected =
        {
            0x56, 0x57, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x41, 0x89, 0xD0, 0x48, 0x89, 0xCE, 0x48, 0x8D, 0xB9
        };

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out int bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out int bytesWritten);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        // 启动时清理残留的旧修改器进程（升级后旧窗口会显示旧界面）
        private void KillStalePicker()
        {
            int killed = 0;
            try
            {
                IntPtr hwnd = FindWindow(null, PickerWindowTitle);
                if (hwnd != IntPtr.Zero)
                {
                    uint pid;
                    GetWindowThreadProcessId(hwnd, out pid);
                    if (pid != 0)
                    {
                        try { using (var p = Process.GetProcessById((int)pid)) { p.Kill(); killed++; } } catch { }
                    }
                }
                foreach (var p in Process.GetProcessesByName("powershell"))
                {
                    try
                    {
                        if (p.MainWindowTitle == PickerWindowTitle) { p.Kill(); killed++; }
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                if (killed > 0)
                {
                    Log("stale picker processes killed: " + killed);
                    System.Threading.Thread.Sleep(500);
                }
            }
            catch (Exception ex) { Log("KillStalePicker failed: " + ex.Message); }
        }

        public void StartEx(IModLoaderV1 loaderApi, IModConfigV1 modConfigApi)
        {
            _loader = (IModLoader)loaderApi;
            _modConfig = (IModConfig)modConfigApi;

            _modDir = _loader.GetDirectoryForModId(_modConfig.ModId);
            _logPath = Path.Combine(_modDir, "questwatch.log");
            Log("=== questbalance v10 (native HP setter + host-authoritative sync) ===");
            try { AppDomain.CurrentDomain.UnhandledException += (s, e) => { try { Log("UNHANDLED EXCEPTION: " + e.ExceptionObject); } catch { } }; } catch { }

            try { Directory.CreateDirectory(UserDir); } catch { }
            try
            {
                string cfgDir = ((IModLoaderV3)loaderApi).GetModConfigDirectory(modConfigApi.ModId);
                _config = Config.Load(cfgDir);
            }
            catch { _config = new Config(); }
            LoadConfig();
            LoadQuestOverrides();
            LoadQuestTable();

            try
            {
                var proc = Process.GetCurrentProcess();
                _process = new IntPtr(-1);
                _base = proc.MainModule.BaseAddress.ToInt64();
            }
            catch (Exception ex) { Log("base read failed: " + ex); }
            InitMonsterEnhance(UserDir);

            // hook entity init for health scaling
            try
            {
                WeakReference<Reloaded.Hooks.Definitions.IReloadedHooks> hooksRef = ((IModLoaderV1)loaderApi).GetController<Reloaded.Hooks.Definitions.IReloadedHooks>();
                if (hooksRef != null && hooksRef.TryGetTarget(out _hooks))
                {
                    // 入口字节校验必须在 CreateHook 之前做（hook 之后入口已被改写）
                    bool initOk = false;
                    try
                    {
                        byte[] initBytes = new byte[16];
                        initOk = ReadProcessMemory(_process, (IntPtr)(_base + InitRva), initBytes, 16, out int initRead) && initRead == 16;
                        if (initOk) for (int i = 0; i < 16; i++) if (initBytes[i] != InitExpected[i]) { initOk = false; break; }
                        Log("Init verify (pre-hook): " + initOk);
                    }
                    catch { }

                    // 2.1.1.0 的血泪教训：入口字节对不上时 CreateHook 仍会把那个地址丢给 IcedPatcher，
                    // 它先改内存再抛 "Can't encode an invalid instruction"，随后 coreclr 0x80131506 直接崩进程。
                    // 所以校验不通过就绝不挂 —— 宁可不缩放血量，也不能让游戏起不来。
                    if (!initOk)
                    {
                        Log("init hook SKIPPED: 0x" + InitRva.ToString("X") + " 入口字节不匹配 —— 游戏可能又更新了，InitRva 需重新定位；本次血量缩放不生效，但不会再崩");
                    }
                    else
                    {
                        _initHook = _hooks.CreateHook<InitFn>(OnInit, _base + InitRva);
                        _initHook.Activate();
                        Log("health hook activated at RVA 0x" + InitRva.ToString("X") + " (table=" + _questDif.Count + " quests)");
                    }
                    // 联机诊断 hook 只在对应开关打开时创建（默认全关则不挂到联机函数上，避免概率性卡加载）
                    if (_diagLobby) InitLobbyHook();
                    if (_diagChgMatch) InitChgMatchHook();
                    if (_diagSetMatchMode) InitSetModeHook();
                    if (_diagWrapSend || _capturePackets) InitWrapSendHook();
            InitEnemyBuffHook();
            InitCrystalHook();   // 2026-11-24：路西法狂攻不启用，试炼球/三剑血量由本 mod 按它的数值实现
            InitHostProbe();





                    _inst = this;
                    _vehKeepAlive = OnVeh;
                    if (_diagVeh) { _vehHandle = AddVectoredExceptionHandler(1, _vehKeepAlive); Log("VEH registered for watchpoint"); }
                }
                else
                {
                    Log("IReloadedHooks not available - health scaling disabled");
                }
            }
            catch (Exception ex) { Log("health hook failed: " + ex); }

            // 升级后残留的旧修改器进程会显示旧界面：启动前先清掉，再拉新脚本
            KillStalePicker();

            // auto-launch the picker (hidden)
            try
            {
                if (FindWindow(null, PickerWindowTitle) == IntPtr.Zero)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "powershell",
                        Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(_modDir, "switcher", "switcher.ps1") + "\" -Hidden",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    Log("picker auto-launched (hidden)");
                }
                else
                {
                    Log("picker already running");
                }
            }
            catch (Exception ex) { Log("picker launch failed: " + ex.Message); }

            try
            {
                _timer = new Timer(_ => Poll(), null, 4000, 30);
            }
            catch (Exception ex) { Log("timer failed: " + ex); }

            try
            {
                // 物品掉落改写默认关闭（UI 已移除）；只有用户手动放 drop_enable.txt 才启用
                if (File.Exists(Path.Combine(UserDir, "drop_enable.txt")))
                {
                    _drop = new RewardDrop(UserDir, Log);
                    if (_drop.Load()) _drop.StartLocate();
                }
                else
                {
                    Log("DROP: item-drop rewrite disabled (no drop_enable.txt)");
                }
            }
            catch (Exception ex) { Log("DROP init failed: " + ex.Message); }

            // 启动 HUD 覆盖层（原生 Win32 分层窗口，不依赖游戏 UI 函数，不会被签名失效影响）
            // ⚠ 2026-12-10：在游戏进程内创建窗口会引发 coreclr 0x80131506 崩溃（HUD started 后 8ms 即崩）。
            //   已改为独立进程方案（见 hud\gbfr_hud.ps1），mod 只负责写数据文件。
            //   这里保留调用开关，默认关闭，避免再拖崩游戏。
            if (Environment.GetEnvironmentVariable("GBFR_QUEST_HUD_INPROC") == "1")
            {
                try
                {
                    HudOverlay.Start(40, 120, 20);
                    Log("HUD overlay started at (40,120) font=20 (in-process, experimental)");
                }
                catch (Exception ex) { Log("HUD start failed: " + ex.Message); }
            }
            else
            {
                Log("HUD: in-process overlay disabled (use standalone hud process)");
            }

            // 启动独立 HUD 进程（PowerShell + WinForms 透明窗口，读 hud.json）
            if (_hudFileMode)
            {
                try
                {
                    string hudScript = Path.Combine(_modDir, "hud", "gbfr_hud.ps1");
                    if (!IsHudEnabledByConfig())
                    {
                        Log("HUD: hud_config.json enabled=false, skip launch");
                    }
                    else if (File.Exists(hudScript))
                    {
                        // 先杀掉可能残留的旧 HUD 进程（按窗口标题）
                        try
                        {
                            foreach (var hp in Process.GetProcessesByName("powershell"))
                            {
                                try { if (hp.MainWindowTitle == "GBFR Quest HUD") { hp.Kill(); hp.WaitForExit(800); } }
                                catch { }
                                finally { hp.Dispose(); }
                            }
                        }
                        catch { }
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "powershell",
                            Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + hudScript + "\"",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        Log("HUD: standalone process launched");
                    }
                    else Log("HUD: script not found: " + hudScript);
                }
                catch (Exception ex) { Log("HUD launch failed: " + ex.Message); }
            }
        }

        /// <summary>
        /// 读 hud_config.json 的 enabled（F2「血量显示」页的总开关）。
        /// 文件不存在 / 空 / 解析失败 都按 true（与 HUD 脚本的容错保持一致）。
        /// </summary>
        private static bool IsHudEnabledByConfig()
        {
            try
            {
                string p = Path.Combine(UserDir, "hud_config.json");
                if (!File.Exists(p)) return true;
                string txt = File.ReadAllText(p);
                if (string.IsNullOrWhiteSpace(txt)) return true;
                using var doc = System.Text.Json.JsonDocument.Parse(txt);
                if (doc.RootElement.TryGetProperty("enabled", out var e)
                    && e.ValueKind == System.Text.Json.JsonValueKind.False) return false;
            }
            catch { }
            return true;
        }

        private void LoadQuestTable()
        {
            try
            {
                string path = Path.Combine(_modDir, "任务难度表.json");
                if (!File.Exists(path)) { Log("quest table not found: " + path); return; }
                string json = File.ReadAllText(path);
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    foreach (JsonElement e in doc.RootElement.EnumerateArray())
                    {
                        string id = e.GetProperty("Id").GetString();
                        string dif = e.GetProperty("DIF").GetString();
                        if (id != null && dif != null) _questDif[id.ToUpperInvariant()] = dif;
                    }
                }
                Log("quest table loaded: " + _questDif.Count + " entries");
            }
            catch (Exception ex) { Log("quest table load failed: " + ex.Message); }
        }

        private string ResolveConfigPath()
        {
            if (File.Exists(UserConfigPath)) return UserConfigPath;
            if (_modDir != null)
            {
                string local = Path.Combine(_modDir, "Config.json");
                if (File.Exists(local)) return local;
            }
            return UserConfigPath;
        }

        private void LoadConfig()
        {
            try
            {
                string cfg = ResolveConfigPath();
                if (!File.Exists(cfg)) return;
                _cfgLastWrite = File.GetLastWriteTime(cfg);
                string txt = File.ReadAllText(cfg);
                _cfgContent = txt;
                Match em = Regex.Match(txt, "\"Enable\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                _enable = !(em.Success && em.Groups[1].Value.Equals("false", StringComparison.OrdinalIgnoreCase));
                Match hm = Regex.Match(txt, "\"HealthScale\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                _healthScale = !(hm.Success && hm.Groups[1].Value.Equals("false", StringComparison.OrdinalIgnoreCase));
                Match om = Regex.Match(txt, "\"OverrideNormal\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                _overrideNormal = om.Success && om.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);

                int pi = txt.IndexOf("\"Presets\"", StringComparison.OrdinalIgnoreCase);
                if (pi >= 0)
                {
                    int lb = txt.IndexOf('[', pi);
                    int rb = txt.IndexOf(']', lb);
                    if (lb >= 0 && rb > lb)
                    {
                        string inner = txt.Substring(lb + 1, rb - lb - 1);
                        foreach (Match m in Regex.Matches(inner, "\"([0-9A-Fa-f]+)\""))
                        {
                            if (uint.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out uint id))
                            {
                                _targetQuestId = id;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Log("config load failed: " + ex.Message); }

            Log("CONFIG: target=0x" + _targetQuestId.ToString("X8") + " enable=" + _enable + " healthScale=" + _healthScale + " fromPath=" + ResolveConfigPath());
        }

        private uint ReadQuestId()
        {
            byte[] slotBytes = new byte[8];
            if (!ReadProcessMemory(_process, (IntPtr)(_base + QuestSlotRva), slotBytes, 8, out int r1) || r1 != 8) return 0;
            long qm = BitConverter.ToInt64(slotBytes, 0);
            if (qm == 0) return 0;
            byte[] idBytes = new byte[4];
            if (!ReadProcessMemory(_process, (IntPtr)(qm + QuestIdOffset), idBytes, 4, out int r2) || r2 != 4) return 0;
            return BitConverter.ToUInt32(idBytes, 0);
        }

        private double GetMultiplier(uint questId)
        {
            // 单任务覆盖（任务覆盖.json）
            if (_questOverrides.Count > 0 && _questOverrides.TryGetValue(questId, out var ov)) return ov.Health;
            // Zero quest (炼狱)
            if (questId == 0x00407321) return _rt.HealthZero;
            // Lucifer / Beelzebub quests handled by their own dedicated mods
            if (questId == 0x0040B313 || questId == 0x0040B314) return 1.0;

            // 按游戏内难度页分档（任务 ID 段）
            string key = questId.ToString("X6");
            string seg = key.Substring(0, 3);
            if (seg == "401" || seg == "402" || seg == "403") return _rt.HealthEasy;
            if (seg == "404" || seg == "405" || seg == "406") return _rt.HealthHard;
            if (seg == "407") return _rt.HealthZakka;
            if (seg == "408" || seg == "409" || seg == "40A") return _rt.HealthChaos;
            if (seg == "40B") return _rt.HealthEndless;   // 无尽（临界系列）

            if (!_questDif.TryGetValue(key, out string dif) || dif == null) return 1.0;
            Match m = Regex.Match(dif, @"DIF_(\d+)");
            if (!m.Success) return 1.0;
            int n = int.Parse(m.Groups[1].Value);
            if (n <= 60) return _rt.HealthEasy;
            if (n <= 115) return _rt.HealthHard;
            if (n <= 330) return _rt.HealthZakka;
            return _rt.HealthChaos;
        }

        private double GetDamageMultiplier(uint questId)
        {
            if (_config == null) return 1.0;
            if (_questOverrides.Count > 0 && _questOverrides.TryGetValue(questId, out var ov)) return ov.Damage;
            if (questId == 0x00407321) return _rt.DamageZero;
            if (questId == 0x0040B313 || questId == 0x0040B314) return 1.0;

            string key = questId.ToString("X6");
            string seg = key.Substring(0, 3);
            if (seg == "401" || seg == "402" || seg == "403") return _rt.DamageEasy;
            if (seg == "404" || seg == "405" || seg == "406") return _rt.DamageHard;
            if (seg == "407") return _rt.DamageZakka;
            if (seg == "408" || seg == "409" || seg == "40A") return _rt.DamageChaos;
            if (seg == "40B") return _rt.DamageEndless;   // 无尽（临界系列）

            if (!_questDif.TryGetValue(key, out string dif) || dif == null) return 1.0;
            Match m = Regex.Match(dif, @"DIF_(\d+)");
            if (!m.Success) return 1.0;
            int n = int.Parse(m.Groups[1].Value);
            if (n <= 60) return _rt.DamageEasy;
            if (n <= 115) return _rt.DamageHard;
            if (n <= 330) return _rt.DamageZakka;
            return _rt.DamageChaos;
        }

        // 基础昏厥积累百分比（100 = 原版；10 = 只剩 10%，越小越难昏厥），按任务难度分段取
        private double GetStunSlotMultiplier(uint questId)
        {
            // 单任务覆盖优先（与血量/伤害同一套覆盖表）
            if (_questOverrides.Count > 0 && _questOverrides.TryGetValue(questId, out var ov) && ov.Stun > 0)
                return ClampStunPct(ov.Stun);
            if (questId == 0x00407321) return ClampStunPct(_rt.StunZero);
            if (questId == 0x0040B313 || questId == 0x0040B314) return 100.0;

            string key = questId.ToString("X6");
            string seg = key.Substring(0, 3);
            if (seg == "401" || seg == "402" || seg == "403") return ClampStunPct(_rt.StunEasy);
            if (seg == "404" || seg == "405" || seg == "406") return ClampStunPct(_rt.StunHard);
            if (seg == "407") return ClampStunPct(_rt.StunZakka);
            if (seg == "408" || seg == "409" || seg == "40A") return ClampStunPct(_rt.StunChaos);
            if (seg == "40B") return ClampStunPct(_rt.StunEndless);

            if (!_questDif.TryGetValue(key, out string dif) || dif == null) return 100.0;
            Match m = Regex.Match(dif, @"DIF_(\d+)");
            if (!m.Success) return 100.0;
            int n = int.Parse(m.Groups[1].Value);
            if (n <= 60) return ClampStunPct(_rt.StunEasy);
            if (n <= 115) return ClampStunPct(_rt.StunHard);
            if (n <= 330) return ClampStunPct(_rt.StunZakka);
            return ClampStunPct(_rt.StunChaos);
        }

        private static double ClampStunPct(double pct)
        {
            if (!double.IsFinite(pct) || pct <= 0) return 100.0;
            if (pct < 1.0) return 1.0;
            if (pct > 500.0) return 500.0;   // 上限放宽到 500%：滑块 1~5 倍都能生效
            return pct;
        }

        // 昏厥冷却倍率（1 = 原版；0 = 无冷却；0~5）：单任务覆盖优先，其次按任务 ID 段/难度分段
        private double GetStunCooldownMultiplier(uint questId)
        {
            if (questId == 0) return 1.0;
            if (_questOverrides.Count > 0 && _questOverrides.TryGetValue(questId, out var ov) && ov.StunCd >= 0)
                return ClampStunCd(ov.StunCd);
            if (questId == 0x00407321) return ClampStunCd(_rt.StunCdZero);
            if (questId == 0x0040B313 || questId == 0x0040B314) return 1.0;

            string key = questId.ToString("X6");
            string seg = key.Substring(0, 3);
            if (seg == "401" || seg == "402" || seg == "403") return ClampStunCd(_rt.StunCdEasy);
            if (seg == "404" || seg == "405" || seg == "406") return ClampStunCd(_rt.StunCdHard);
            if (seg == "407") return ClampStunCd(_rt.StunCdZakka);
            if (seg == "408" || seg == "409" || seg == "40A") return ClampStunCd(_rt.StunCdChaos);
            if (seg == "40B") return ClampStunCd(_rt.StunCdEndless);

            // 其他段：回退 DIF 阈值，再不行用怪物增强页的全局值
            if (!_questDif.TryGetValue(key, out string dif) || dif == null) return ClampStunCd(_rt.StunCooldown);
            Match m = Regex.Match(dif, @"DIF_(\d+)");
            if (!m.Success) return ClampStunCd(_rt.StunCooldown);
            int n = int.Parse(m.Groups[1].Value);
            if (n <= 60) return ClampStunCd(_rt.StunCdEasy);
            if (n <= 115) return ClampStunCd(_rt.StunCdHard);
            if (n <= 330) return ClampStunCd(_rt.StunCdZakka);
            return ClampStunCd(_rt.StunCdChaos);
        }

        private static double ClampStunCd(double m)
        {
            if (!double.IsFinite(m) || m < 0) return 1.0;
            if (m > 5.0) return 5.0;
            return m;
        }

        // Boss 出招冷却倍率（1 = 原版；<1 = 冷却缩短、出招更勤；>1 = 冷却变长、更懒）
        // 优先级：单任务覆盖 > Zero 专用 > 按任务 ID 段 > 全局微调
        private double GetBossCoolMultiplier(uint questId)
        {
            if (questId == 0) return 1.0;
            if (_questOverrides.Count > 0 && _questOverrides.TryGetValue(questId, out var ov) && ov.BossCool > 0)
                return ClampBossCool(ov.BossCool);
            if (questId == 0x00407321) return ClampBossCool(_rt.BossCoolZero);
            if (questId == 0x0040B313 || questId == 0x0040B314) return 1.0;

            string key = questId.ToString("X6");
            string seg = key.Substring(0, 3);
            if (seg == "401" || seg == "402" || seg == "403") return ClampBossCool(_rt.BossCoolEasy);
            if (seg == "404" || seg == "405" || seg == "406") return ClampBossCool(_rt.BossCoolHard);
            if (seg == "407") return ClampBossCool(_rt.BossCoolZakka);
            if (seg == "408" || seg == "409" || seg == "40A") return ClampBossCool(_rt.BossCoolChaos);
            if (seg == "40B") return ClampBossCool(_rt.BossCoolEndless);
            return ClampBossCool(_rt.BossCool);
        }

        private static double ClampBossCool(double v)
        {
            if (!double.IsFinite(v) || v <= 0) return 1.0;
            if (v < 0.05) return 0.05;
            if (v > 5.0) return 5.0;
            return v;
        }

        // OD 减伤 / 破防伤害倍率（1 = 原版）：单任务覆盖优先，否则按任务 ID 段，最后回退怪物增强页全局值
        private double GetOdRateMultiplier(uint questId)
        {
            if (questId == 0) return 1.0;
            if (_questOverrides.Count > 0 && _questOverrides.TryGetValue(questId, out var ov)) return ClampOdRate(ov.OdRate);
            string key = questId.ToString("X6");
            string seg = key.Substring(0, 3);
            if (seg == "401" || seg == "402" || seg == "403") return ClampOdRate(_rt.OdRateEasy);
            if (seg == "404" || seg == "405" || seg == "406") return ClampOdRate(_rt.OdRateHard);
            if (seg == "407") return ClampOdRate(_rt.OdRateZakka);
            if (seg == "408" || seg == "409" || seg == "40A") return ClampOdRate(_rt.OdRateChaos);
            if (seg == "40B") return ClampOdRate(_rt.OdRateEndless);
            return ClampOdRate(_rt.OdRate);
        }

        private double GetBreakDamageMultiplier(uint questId)
        {
            if (questId == 0) return 1.0;
            if (_questOverrides.Count > 0 && _questOverrides.TryGetValue(questId, out var ov)) return ClampOdRate(ov.BreakDamage);
            string key = questId.ToString("X6");
            string seg = key.Substring(0, 3);
            if (seg == "401" || seg == "402" || seg == "403") return ClampOdRate(_rt.BreakDamageEasy);
            if (seg == "404" || seg == "405" || seg == "406") return ClampOdRate(_rt.BreakDamageHard);
            if (seg == "407") return ClampOdRate(_rt.BreakDamageZakka);
            if (seg == "408" || seg == "409" || seg == "40A") return ClampOdRate(_rt.BreakDamageChaos);
            if (seg == "40B") return ClampOdRate(_rt.BreakDamageEndless);
            return ClampOdRate(_rt.BreakDamage);
        }

        private static double ClampOdRate(double v)
        {
            if (!double.IsFinite(v) || v < 0.1) return 1.0;
            if (v > 20.0) return 20.0;
            return v;
        }

        // 生效的基础昏厥积累百分比 = 难度百分比 × 全局微调百分比 / 100（默认都是 100 = 原版）
        private double EffectiveStunSlotMultiplier()
        {
            double basePct = GetStunSlotMultiplier(ReadQuestId());
            double global = (_rt == null || !double.IsFinite(_rt.Stun) || _rt.Stun <= 0) ? 100.0 : _rt.Stun;
            double result = basePct * global / 100.0;
            return ClampStunPct(result);
        }

        private void OnInit(IntPtr actor, int parameter)
        {
            try { _initHook.OriginalFunction(actor, parameter); }
            catch { }
            // 只记录原始血量，真正的缩放放到实体首次 Update（此时网络组件已就绪，才能广播给客机）
            try { CaptureInitialHealth(actor); }
            catch (Exception ex) { Log("health capture exception: " + ex.Message); }
        }

        private void CaptureInitialHealth(IntPtr actor)
        {
            if (!_masterEnabled || !_healthScale) return;
            if (actor == IntPtr.Zero) return;
            byte[] hp = ReadMem((long)actor + HpOffset, 16);
            if (hp == null) return;
            ulong cur = BitConverter.ToUInt64(hp, 0);
            ulong max = BitConverter.ToUInt64(hp, 8);
            if (cur == 0 || max == 0 || max < 10000UL) return; // 只记大型敌人，跳过玩家/小物体
            lock (_lock)
            {
                _initHp[(long)actor] = (cur, max);
                _enemyActors.Add((long)actor);   // 顺带登记给「boss 出招冷却」用（这里已过滤掉小物体，只剩大型敌人）
                if (_hpInitLogCount < 200)
                {
                    _hpInitLogCount++;
                    Log("HP_INIT | actor=0x" + ((long)actor).ToString("X") + " | " + cur + "/" + max);
                }
            }
        }

        private void TryScaleHealthNow(IntPtr manager)
        {
            if (!_masterEnabled || !_healthScale) return;
            long m = manager.ToInt64();
            if (m == 0) return;
            long actor = m - BuffMgrOffset;
            // 快速路径：已缩放过的实体直接跳过，避免每帧重复读内存（双 boss 联机时减少 hook 开销）
            lock (_lock) { if (_scaledActors.Contains((IntPtr)actor)) return; }
            // 只处理敌人（用 actor 的 vtable 查白名单，再校验 manager 的 vtable 对应关系；
            // 注意：EnemyMgrVtables 的 key 是 actor 的 vtable RVA，value 是 manager 的 vtable RVA）
            long actorVt = ReadPtr64(actor);
            if (actorVt == 0) return;
            long mgrVt;
            if (!EnemyMgrVtables.TryGetValue(actorVt - _base, out mgrVt))
            {
                // 未知类型：结构校验通过就自动登记并继续缩放（不再依赖静态白名单）
                long hpVtU = ReadPtr64(actor + HpComponentOffset);
                long netVtU = ReadPtr64(actor + NetworkComponentOffset);
                byte[] hpU = ReadMem(actor + HpOffset, 16);
                long mgrVtU = ReadPtr64(m) - _base;
                bool ok = false;
                if (hpVtU != 0 && netVtU != 0 && hpU != null)
                {
                    ulong cU = BitConverter.ToUInt64(hpU, 0);
                    ulong mU = BitConverter.ToUInt64(hpU, 8);
                    long hRel = hpVtU - _base, nRel = netVtU - _base;
                    bool vtableLike = hRel > 0x1000000 && hRel < 0x20000000 && nRel > 0x1000000 && nRel < 0x20000000;
                    bool hpSane = mU > 0 && cU <= mU;
                    if (vtableLike && hpSane) { ok = true; }
                }
                if (ok)
                {
                    lock (_lock)
                    {
                        EnemyMgrVtables[actorVt - _base] = mgrVtU;
                        HpCompVtables[actorVt - _base] = (hpVtU - _base, netVtU - _base);
                    }
                    Log("VT_AUTO | actor=0x" + actor.ToString("X") + " vt=0x" + (actorVt - _base).ToString("X") + " hpCompVt=0x" + (hpVtU - _base).ToString("X") + " netCompVt=0x" + (netVtU - _base).ToString("X") + " mgrVt=0x" + mgrVtU.ToString("X") + "（自动登记，继续缩放）");
                    mgrVt = mgrVtU;
                }
                else
                {
                    lock (_lock) { if (!_unknownVtLogged.Add(actorVt - _base)) return; }
                    Log("VT_UNKNOWN | actor=0x" + actor.ToString("X") + " vt=0x" + (actorVt - _base).ToString("X") + "（结构校验未通过，跳过）");
                    return;
                }
            }
            if (ReadPtr64(m) != _base + mgrVt) { HpDiagOnce(actor, "manager vtable mismatch"); return; }
            // 组件校验（照搬扎斯巴/刀舞会）：HP 组件与网络组件的 vtable 必须与白名单一致，否则不写
            if (HpCompVtables.TryGetValue(actorVt - _base, out var compVt))
            {
                long hpVtNow = ReadPtr64(actor + HpComponentOffset);
                if (hpVtNow - _base != compVt.Hp) return;
            }
            (ulong Current, ulong Max) init;
            lock (_lock)
            {
                if (_scaledActors.Contains((IntPtr)actor)) return;
                if (!_initHp.TryGetValue(actor, out init))
                {
                    // 照搬扎斯巴：没有 Init 记录（脚本召唤/换阶段的 boss 不走 Init 钩子）就用当前血量当原值，按比例缩放
                    byte[] capture = ReadMem(actor + HpOffset, 16);
                    if (capture == null) { HpDiagOnce(actor, "no init record"); return; }
                    ulong cCap = BitConverter.ToUInt64(capture, 0);
                    ulong mCap = BitConverter.ToUInt64(capture, 8);
                    if (cCap == 0 || mCap == 0 || cCap > mCap) { HpDiagOnce(actor, "no init record (hp invalid)"); return; }
                    init = (cCap, mCap);
                    _initHp[actor] = init;
                    Log("HP_CAPTURE | actor=0x" + actor.ToString("X") + " 无Init记录，用当前血量当原值 " + cCap + "/" + mCap);
                }
            }

            uint qid = ReadQuestId();
            if (qid == 0) return;
            // 强制任务替换场景：入口任务只是占位，按目标任务难度缩放
            if (_enable && (_isRandomQuest || _overrideNormal) && _targetQuestId != 0 && (qid == _entryQid || qid == 0x00F00000)) qid = _targetQuestId;

            double mult = GetMultiplier(qid);
            if (_rt != null) mult *= _rt.MonsterHp;
            // Zero 试炼三剑的血量由 ApplyZeroSwords 专门设置（2.45/3.85/3.15 亿），这里绝不能再乘任务倍率，
            // 否则会变成 34.3/53.9/44.1 亿（2026-11-24 实测：三剑被乘了 14 倍）。
            if (qid == 0x00407321 && actorVt - _base == ZeroSwordActorVtRva) { HpDiagOnce(actor, "zero trial sword: skip quest multiplier"); return; }
            if (actorVt - _base == ZeroOrbVtRva) return;   // Zero 试炼球：血量只走初始化参数，不吃任务倍率
            // 变身 boss：默认仍缩放血量（沿用 2026-11-22 的行为），但绝不广播。
            // 血泪教训（2026-11-23 连崩 3 次）：变身瞬间调原生 SendBoth/SendMax 会撞失效指针 → 0xC0000005，
            // C# 的 catch 接不住「损坏状态异常」，进程直接终止。延迟 300ms/2000ms、单发、各种校验都只是降概率。
            // 所以这里要么「缩放但不广播」（TransformBossHp=true，房主有血量/客机不同步），
            // 要么「完全不缩放」（false，两边都原版、不崩不卡但 boss 很脆）。
            // 变身 boss 在「联机」时直接跳过血量缩放（单机仍然缩放）。
            // 原因（2026-11-24 四次崩溃 + Windows 事件日志 0xC0000005 堆栈全部指向发包函数）：
            //   游戏原生的 SendMax/SendCurrent/SendBoth 在联机 + 变身期会被我们的调用踩到已销毁的实体，
            //   而 .NET 的 catch 接不住「损坏状态异常」，进程直接终止。延迟 300ms/2s、单发、拆包、实体校验全试过，
            //   都只是降低概率 —— 昨天成功那次是运气好，不是路径安全。
            // 结论：要做血量倍率就只能在单机；联机时变身 boss 保持原版血量，房主客机天然一致（不崩、不卡动画）。
            // 变身 boss：默认「联机时跳过缩放」（安全）；实验开关打开时联机也缩放，并在广播前走加强校验。
            bool allowTransformOnline = _rt != null && _rt.TransformBossBroadcast;
            if (IsSpecialBoss(actorVt) && (!_rt.TransformBossHp || (GetOnlineStatus() == true && !allowTransformOnline)))
            {
                HpDiagOnce(actor, "special boss hp scaling skipped (online transform boss unsafe)");
                return;
            }
            if (allowTransformOnline && IsSpecialBoss(actorVt))
            {
                Log("TRANSFORM_EXPERIMENT | actor=0x" + actor.ToString("X") + " 变身 boss 联机缩放已允许（实验开关），广播走加强校验");
            }
            // 第二形态：不缩放血量。两边都保持原版 → 变身继承的比例天然一致 → 客机不会卡变身动画；
            // 同时也永远不会走到「第二形态广播」那条会 0xC0000005 的路径。
            if (SecondFormBossVtables.Contains(actorVt - _base))
            {
                HpDiagOnce(actor, "second form: hp scaling skipped (keep vanilla so host/guest match)");
                return;
            }
            bool noBroadcastBoss = IsNoBroadcastBoss(actorVt);
            // 实验开关：允许变身 boss 也尝试广播（走 FlushPendingSends 的加强校验，仍有崩的风险）
            if (noBroadcastBoss && _rt != null && _rt.TransformBossBroadcast)
            {
                Log("TRANSFORM_EXPERIMENT | 第二形态广播闸已放开（实验开关），将走加强校验路径");
                noBroadcastBoss = false;
            }
            bool restoredOnce; lock (_lock) { restoredOnce = _restoredActors.Contains(actor); }
            if (restoredOnce)
            {
                // 连战/变身时 actor 会被复用：若它已满血重置（cur == max == 原版上限），说明是新的一轮，清掉死亡还原标记重新缩放
                byte[] rbHp = ReadMem(actor + HpOffset, 16);
                if (rbHp != null)
                {
                    ulong rbCur = BitConverter.ToUInt64(rbHp, 0);
                    ulong rbMax = BitConverter.ToUInt64(rbHp, 8);
                    if (rbCur > 0 && rbCur == rbMax && init.Max > 0 && rbMax == init.Max)
                    {
                        lock (_lock) { _restoredActors.Remove(actor); _scaledActors.Remove((IntPtr)actor); _scaledHp.Remove(actor); }
                        Log("HP_REBIRTH | actor=0x" + actor.ToString("X") + " 满血重置，清除死亡还原标记重新缩放");
                        restoredOnce = false;
                    }
                }
                if (restoredOnce) { HpDiagOnce(actor, "already death-restored"); return; }
            }
            if (Math.Abs(mult - 1.0) < 0.001) { HpDiagOnce(actor, "mult=1"); return; }

            byte[] now = ReadMem(actor + HpOffset, 16);
            if (now == null) return;
            ulong cur = BitConverter.ToUInt64(now, 0);
            ulong max = BitConverter.ToUInt64(now, 8);
            if (max != init.Max) { HpDiagOnce(actor, "max changed since init (init " + init.Max + " now " + max + ")"); return; } // 上限被改（异常），跳过；当前血量变化（受伤/变身继承）按比例缩放

            double newMaxD = (double)max * mult;
            double newCurD = (double)cur / (double)max * newMaxD;
            if (!double.IsFinite(newMaxD) || !double.IsFinite(newCurD)) return;
            if (newMaxD <= 0 || newCurD <= 0 || newMaxD > ulong.MaxValue || newCurD > ulong.MaxValue) return;
            ulong newMax = (ulong)Math.Round(newMaxD);
            ulong newCur = (ulong)Math.Round(newCurD);
            // 结算保护：游戏结算用 32 位整数，最终血量超过安全值且原版不超过时自动截断（保持当前/上限比例；原版已超的如无尽 boss 不压低）
            // 2026-11-23 放宽到 1 万亿（支持 10000 倍档）；结算溢出风险由用户自行承担
            const ulong SafeMaxHp = 1_000_000_000_000UL; // 1 万亿：只防极端溢出
            if (newMax > SafeMaxHp && max <= SafeMaxHp)
            {
                double ratio = (double)newCur / newMax;
                newMax = SafeMaxHp;
                newCur = (ulong)Math.Round(SafeMaxHp * ratio);
                if (newCur == 0) newCur = 1;
                Log("HP_CLAMP | request=" + Math.Round(newMaxD) + " -> " + SafeMaxHp + " (mult=" + mult + ", 防结算溢出)");
            }

            bool? online = GetOnlineStatus();
            if (!online.HasValue) { HpDiagOnce(actor, "online status unknown"); return; }
            bool onlineNow = online.Value;
            if (onlineNow)
            {
                if (!IsHostSession()) { HpDiagOnce(actor, "guest (not host)"); return; } // 客机不缩放，等房主广播
                // 在线时必须等网络组件就绪再写+广播，避免「血量已缩放但没发出去」导致客机不同步
                if (!NetworkReady(actor, out bool readyOnline) || !readyOnline)
                {
                    lock (_lock)
                    {
                        if (_hpWaitLogged.Add((IntPtr)actor))
                            Log("HP_SCALE_WAIT | actor=0x" + actor.ToString("X") + " network not ready (will retry)");
                    }
                    return;
                }
            }

            if (_setMaxFn == null || _setCurrentFn == null) return;
            long hpComp = actor + HpComponentOffset;
            long netComp = actor + NetworkComponentOffset;
            _setMaxFn(new IntPtr(hpComp), newMax);
            _setCurrentFn(new IntPtr(hpComp), newCur);

            byte[] verify = ReadMem(actor + HpOffset, 16);
            if (verify == null) return;
            ulong vCur = BitConverter.ToUInt64(verify, 0);
            ulong vMax = BitConverter.ToUInt64(verify, 8);
            if (vCur != newCur || vMax != newMax)
            {
                Log("HP write verify failed | actor=0x" + actor.ToString("X") + " want=" + newCur + "/" + newMax + " got=" + vCur + "/" + vMax);
                return;
            }

            // 联机：和扎斯巴 / ZeroLucifer 同一套——写完当帧立刻广播，不延迟、不重试。
            // 发送前由 BroadcastHpNow 做双读校验（实体 / HP / 网络组件），任何漂移就跳过这一帧。
            lock (_lock)
            {
                _scaledActors.Add((IntPtr)actor);
                _scaledHp[actor] = (newCur, newMax);
            }
            if (onlineNow && !_noLinkBroadcast && !noBroadcastBoss) BroadcastHpNow(actor, newMax, newCur);
            Log("HP_SCALED | quest=0x" + qid.ToString("X8") + " mult=" + mult + " | " + cur + "/" + max + " -> " + newCur + "/" + newMax + " | vt=0x" + (actorVt - _base).ToString("X") + (IsSpecialBoss(actorVt) ? " [特殊boss]" : "") + " | online=" + onlineNow + " sent=" + (onlineNow ? ((_noLinkBroadcast || noBroadcastBoss) ? (_noLinkBroadcast ? "skipped(联机不广播)" : "skipped(变身boss不广播)") : "now(当帧)") : "false"));
            try {
                LoadEnemyNames();
                uint tid = GetActorTypeId(actor);
                string ename = LookupEnemyName(tid);
                lock (_lock)
                {
                    if (_enemyScannedActors.Add(actor))
                        Log("ENEMY_ID | actor=0x" + actor.ToString("X") + " typeId=0x" + tid.ToString("X8") + " name=" + (ename ?? "<未命中>"));
                }
            } catch { }
        }

        // 球的血量广播（照搬 ZeroLucifer 的 Tick/pending 机制）：
        //   - 不在 CrystalStart hook 里直接发（那时网络没就绪、且可能用的是解引用指针）
        //   - 每帧检查 pending 队列，确认 NetworkReady + 实体仍是球 + HP 合理，再用 actor+1848 地址发 5/06(max)+5/07(current)
        private void FlushOrbBroadcast()
        {
            if (_pendingOrbBroadcast.Count == 0) return;
            try { if (GetOnlineStatus() != true || !IsHostSession()) return; } catch { return; }
            long[] keys;
            lock (_lock)
            {
                if (_pendingOrbBroadcast.Count == 0) return;
                keys = new long[_pendingOrbBroadcast.Count];
                _pendingOrbBroadcast.Keys.CopyTo(keys, 0);
            }
            foreach (long actor in keys)
            {
                try
                {
                    if (_sendMaxFn == null || _sendCurrentFn == null) return;
                    if (ReadPtr64(actor) != _base + ZeroOrbVtRva) { lock (_lock) { _pendingOrbBroadcast.Remove(actor); } continue; }
                    if (!NetworkReady(actor, ZeroOrbNetOffset, out bool ready) || !ready) continue;   // 球的网络组件在 1848，下帧再试
                    if (!TryReadActorHp(actor, out ulong cur, out ulong max)) continue;
                    if (max == 0 || max > 10_000_000_000UL || cur == 0 || cur > max) { lock (_lock) { _pendingOrbBroadcast.Remove(actor); } continue; }
                    _sendMaxFn(new IntPtr(actor + ZeroOrbNetOffset), max);
                    _sendCurrentFn(new IntPtr(actor + ZeroOrbNetOffset));
                    lock (_lock) { _pendingOrbBroadcast.Remove(actor); }
                    Log("ZERO_ORB_BROADCAST | actor=0x" + actor.ToString("X") + " | " + cur + "/" + max + " (5/06+5/07)");
                }
                catch { }
            }
        }

        // 当帧立即广播血量（照搬扎斯巴 / ZeroLucifer 的做法）。
        // 发送前双读校验：实体 vtable 仍有效、HP 仍是刚写的值、网络组件指针非空；
        // 任何一项漂移就跳过（宁可这帧不发，也不对着可能已失效的实体调原生发包函数 —— 那是 0xC0000005 的来源）。
        private void BroadcastHpNow(long actor, ulong newMax, ulong newCur)
        {
            try
            {
                if (!IsValidEnemyActor(actor)) { Log("HP_BROADCAST_SKIP | actor=0x" + actor.ToString("X") + " 实体已失效"); return; }
                byte[] v = ReadMem(actor + HpOffset, 16);
                if (v == null || BitConverter.ToUInt64(v, 0) != newCur || BitConverter.ToUInt64(v, 8) != newMax)
                {
                    Log("HP_BROADCAST_SKIP | actor=0x" + actor.ToString("X") + " HP 已漂移（被别的逻辑改过或实体已换）");
                    return;
                }
                long netCompPtr = ReadPtr64(actor + NetworkComponentOffset);
                if (netCompPtr == 0) { Log("HP_BROADCAST_SKIP | actor=0x" + actor.ToString("X") + " 网络组件为空"); return; }
                // 2026-11-24 关键修复：发包函数要的是「actor + 2528 这个地址」，不是解引用后的指针值。
                // ZeroLucifer 三个发包全是 sendBoth(num + 2528, ...) / sendCurrent(num + 2528)。
                long netComp = actor + NetworkComponentOffset;
                if (_sendBothFn == null || _sendMaxFn == null || _sendCurrentFn == null) return;
                if (newCur == newMax) _sendBothFn(new IntPtr(netComp), newMax);
                else { _sendMaxFn(new IntPtr(netComp), newMax); _sendCurrentFn(new IntPtr(netComp)); }
                Log("HP_BROADCAST | actor=0x" + actor.ToString("X") + " " + newCur + "/" + newMax + " (当帧立即)");
            }
            catch (Exception ex) { Log("HP_BROADCAST_FAIL | " + ex.Message); }
        }

        // 总开关关闭时：把已经缩放过的怪物血量按当前比例折算回原版（尽量还原游戏原状）
        private void RestoreScaledHealth()
        {
            if (_setMaxFn == null || _setCurrentFn == null) return;
            try
            {
                var restores = new System.Collections.Generic.List<long>();
                lock (_lock)
                {
                    foreach (var kv in _scaledHp)
                    {
                        if (_initHp.ContainsKey(kv.Key)) restores.Add(kv.Key);
                    }
                }
                if (restores.Count == 0) return;

                bool? online = GetOnlineStatus();
                bool onlineNow = online == true;
                bool isHost = onlineNow && IsHostSession();

                foreach (var actor in restores)
                {
                    (ulong Current, ulong Max) init;
                    if (!_initHp.TryGetValue(actor, out init)) { lock (_lock) { _scaledHp.Remove(actor); } continue; }
                    byte[] now = ReadMem(actor + HpOffset, 16);
                    if (now == null) continue;
                    ulong cur = BitConverter.ToUInt64(now, 0);
                    ulong max = BitConverter.ToUInt64(now, 8);
                    if (max == 0) continue;
                    if (cur > max) cur = max;
                    double ratio = (double)cur / (double)max;
                    ulong newMax = init.Max;
                    ulong newCur = (ulong)Math.Round((double)init.Max * ratio);
                    if (newCur == 0) newCur = 1;
                    long hpComp = actor + HpComponentOffset;
                    _setMaxFn(new IntPtr(hpComp), newMax);
                    _setCurrentFn(new IntPtr(hpComp), newCur);
                    if (isHost && NetworkReady(actor, out bool ready) && ready)
                    {
                        try
                        {
                            _sendMaxFn(new IntPtr(actor + NetworkComponentOffset), newMax);
                            _sendCurrentFn(new IntPtr(actor + NetworkComponentOffset));
                        }
                        catch { }
                    }
                    Log("HP_RESTORED | actor=0x" + actor.ToString("X") + " | " + cur + "/" + max + " -> " + newCur + "/" + newMax);
                }
                lock (_lock) { _scaledActors.Clear(); _scaledHp.Clear(); _initHp.Clear(); }
            }
            catch (Exception ex) { Log("HP restore failed: " + ex.Message); }
        }

        private void Poll()
        {
            try
            {
                long count = Interlocked.Increment(ref _pollCount);

                if (!_checked)
                {
                    _checked = true;
                    // 入口校验已在 CreateHook 之前完成（见 StartEx: Init verify (pre-hook)）
                }

                bool down = (GetAsyncKeyState(HotkeyVk) & 0x8000) != 0;
                if (down && !_hotkeyDown && Environment.TickCount64 - _lastPickerToggle > 400)
                {
                    try
                    {
                    _lastPickerToggle = Environment.TickCount64;
                        IntPtr hwnd = FindWindow(null, PickerWindowTitle);
                        if (hwnd == IntPtr.Zero)
            {
                Log("F2: picker window not found — relaunching");
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(_modDir, "switcher", "switcher.ps1") + "\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex2) { Log("F2 relaunch failed: " + ex2.Message); }
            }
                        else if (IsWindowVisible(hwnd)) { ShowWindow(hwnd, SW_HIDE); Log("F2: picker hidden"); }
                        else { ShowWindow(hwnd, SW_SHOW); SetForegroundWindow(hwnd); Log("F2: picker shown"); }
                    }
                    catch (Exception ex) { Log("F2 failed: " + ex.Message); }
                }
                _hotkeyDown = down;
                bool f9 = (GetAsyncKeyState(0x78) & 0x8000) != 0;
                if (f9 && !_f9Down) { }
                _f9Down = f9;
                bool f10 = (GetAsyncKeyState(0x79) & 0x8000) != 0;
                if (f10 && !_f10Down) { DebugScanString(new byte[] { 0xE3, 0x83, 0xA9, 0xE3, 0x83, 0xB3, 0xE3, 0x83, 0x80, 0xE3, 0x83, 0xA0 }, "randamu", 0x100, 0x100); }
                _f10Down = f10;
                bool f11 = (GetAsyncKeyState(0x7A) & 0x8000) != 0;
                if (f11 && !_f11Down) { Log("F11 disabled"); }
                _f11Down = f11;
                bool f3 = (GetAsyncKeyState(0x78) & 0x8000) != 0;
                if (false && f3)
                {
                    if (_watchArmed)
                    {
                        _watchArmed = false;
                        ApplyWatchToThreads(false);
                        Log("WATCH disarmed");
                    }
                    else
                    {
                        WatchArm();
                    }
                }
                _f12Down = f3;
                if (Interlocked.CompareExchange(ref _watchHitFlag, 0, 0) == 1)
                {
                    Interlocked.Exchange(ref _watchHitFlag, 0);
                    long watchRva = _watchHitRip - _base;
                    Log("WATCH HIT rip=0x" + _watchHitRip.ToString("X") + " rva=0x" + watchRva.ToString("X"));
                    _watchRearmAt = Environment.TickCount64 + 300;
                }
                if (_watchArmed && _watchAutoOffAt != 0 && Environment.TickCount64 >= _watchAutoOffAt)
                {
                    _watchAutoOffAt = 0;
                    _watchArmed = false;
                    ApplyWatchToThreads(false);
                    Log("WATCH auto-disarmed");
                }
                if (_watchArmed && _watchRearmAt != 0 && Environment.TickCount64 >= _watchRearmAt)
                {
                    _watchRearmAt = 0;
                    ApplyWatchToThreads(true);
                }

                try { EnsureResolverPatch(_masterEnabled && _enable && _targetQuestId != 0); EnsureSentinelPatch(false); EnsureRollPatch(false); } catch { }

                try { string we; while (_wrapLogQueue.TryDequeue(out we)) Log(we); } catch { }
                try { string ce; int cn = 0; while (cn++ < 300 && _capQueue.TryDequeue(out ce)) Log(ce); } catch { }
                if (count % 15 == 0)
                {
                    try
                    {
                        string cfg = ResolveConfigPath();
                        if (File.Exists(cfg) && File.ReadAllText(cfg) != _cfgContent)
                        {
                            LoadConfig();
                            LoadQuestOverrides();
                            Log("CONFIG RELOADED target=0x" + _targetQuestId.ToString("X8"));
                        }
                    }
                    catch { }
                      // runtime config hot reload (monster enhance)
                      try
                      {
                          _rt = RuntimeConfig.Load(UserDir);
                          _masterEnabled = _rt.MasterEnable;
                          _capturePackets = _rt.CapturePackets;
                          _diagLobby = _rt.DiagLobby;
                          _diagChgMatch = _rt.DiagChgMatch;
                          _diagSetMatchMode = _rt.DiagSetMatchMode;
                          _diagWrapSend = _rt.DiagWrapSend;
                          _diagVeh = _rt.DiagVeh;
            _forceHost = _rt.ForceHost;
            _noLinkBroadcast = _rt.NoLinkBroadcast;
                          ApplyDefensePatch();
                          PatchOdState(_masterEnabled ? _rt.OverdriveState : 0);
                          ApplyHp2(1.0); // 停用：血量统一走原生 setter + 同步
                          ApplyDmg2(1.0); // 停用：该站点是 HP 设置函数(SetBoth)，不是伤害
                          ApplyStun(1.0); // 已停用：昏厥积累改走 10A 代码注入
                          { double scd = _masterEnabled ? GetStunCooldownMultiplier(ReadQuestId()) : 1.0;
                            if (Math.Abs(scd - _stunCdCached) > 0.001) { _stunCdCached = scd; ApplyStunCooldown(scd); } }
                          { double sg = _masterEnabled ? EffectiveStunSlotMultiplier() / 100.0 : 1.0;
                            if (Math.Abs(sg - _stunGainCached) > 0.001) { _stunGainCached = sg; } }   // 昏厥积累改走 status 134 buff，代码注入不再使用
                          ApplyOdRate(_masterEnabled ? GetOdRateMultiplier(ReadQuestId()) : 1.0, _masterEnabled ? GetBreakDamageMultiplier(ReadQuestId()) : 1.0);
                          _stunSlotCached = _masterEnabled ? EffectiveStunSlotMultiplier() : 1.0;
                          try { if (_masterEnabled) UpdateStunCaps(); } catch { }
                          if (!_masterEnabled)
                          {
                              // 总开关关闭：把已改过的东西尽量还原，并清掉残留的目标状态标记
                              RestoreScaledHealth();
                              if (_sharedTargetMode != 0) { try { WriteMem(_sharedTargetMode + 4, BitConverter.GetBytes(0u)); } catch { } }
                          }
                      }
                      catch { }
                }

                byte[] slotBytes = new byte[8];
                if (!ReadProcessMemory(_process, (IntPtr)(_base + QuestSlotRva), slotBytes, 8, out int read2) || read2 != 8) return;
                long qm = BitConverter.ToInt64(slotBytes, 0);
                if (qm == 0) return;

                byte[] idBytes = new byte[4];
                if (!ReadProcessMemory(_process, (IntPtr)(qm + QuestIdOffset), idBytes, 4, out int read3) || read3 != 4) return;
                uint qid = BitConverter.ToUInt32(idBytes, 0);

                if (qid != 0)
                {
                    if (_taskStartTicks == 0)
                    {
                        _taskStartTicks = Environment.TickCount64;
                        LoadConfig(); // force reload config at quest start (hot-reload is unreliable)
            LoadQuestOverrides();
                        _isRandomQuest = (qid == 0x00F00000);
                        _entryQid = qid;
                        _resolvedScanned = false;
                        _resolverMode = (qid == 0x00F00000) ? 1u : 0u;
                        if (_masterEnabled && qid == 0x00F00000 && _sharedTargetMode != 0) { try { WriteMem(_sharedTargetMode, BitConverter.GetBytes(_targetQuestId)); WriteMem(_sharedTargetMode + 4, BitConverter.GetBytes(1u)); } catch { } }
                        _captureUntil = Environment.TickCount64 + 60000;
                        _stunSlotCached = _masterEnabled ? EffectiveStunSlotMultiplier() : 1.0;
                        _stunCdCached = _masterEnabled ? GetStunCooldownMultiplier(qid) : 1.0;
                        ApplyStunCooldown(_stunCdCached); // 进任务：按任务/难度档应用昏厥冷却
                        _stunGainCached = _masterEnabled ? EffectiveStunSlotMultiplier() / 100.0 : 1.0;
                        ApplyStunGain(1.0);   // 昏厥积累改走 status 134 buff（OnEnemyUpdate 里给 boss 挂），代码注入保持原版
                        // 进任务：按任务/难度档设置 boss 出招冷却倍率（任务结束会停手）
                        _bossCoolApplied = _masterEnabled ? GetBossCoolMultiplier(qid) : 1.0;
                        _coolNextTick = 0;
                        _coolLastSummary = 0;
                        _coolWrites = 0;
                        lock (_lock) { _coolManagers.Clear(); _coolScanLogged.Clear(); }
                        Log("BOSSCOOL START | k=" + _bossCoolApplied.ToString("0.00") + " actors=" + _enemyActors.Count + "（k=1 表示不改）");
                        { string _seg = qid.ToString("X6").Substring(0, 3); _tutorialSeg = (_seg == "401" || _seg == "402" || _seg == "403"); }
                        Log("TASK START 0x" + qid.ToString("X8") + " target=0x" + _targetQuestId.ToString("X8") + " random=" + _isRandomQuest + " override=" + _overrideNormal + " enable=" + _enable);
                        try { _drop?.Apply(qid, GetDropEnabled(qid)); } catch (Exception ex) { Log("DROP apply failed: " + ex.Message); }
                        // 每局开局快照：把本局生效的所有配置/联机状态打出来，方便事后定位
                        try
                        {
                            bool? on = GetOnlineStatus();
                            bool hostNow = on == true && IsHostSession();
                            Log("CFG_SNAPSHOT | quest=0x" + qid.ToString("X8")
                                + " hp=" + GetMultiplier(qid)
                                + " dmg=" + GetDamageMultiplier(qid)
                                + " stunPct=" + GetStunSlotMultiplier(qid)
                                + " monsterHp=" + _rt.MonsterHp
                                + " od=" + GetOdRateMultiplier(qid) + " break=" + GetBreakDamageMultiplier(qid)
                                + " bosscool=" + GetBossCoolMultiplier(qid)
                                + " def=" + _rt.Defense + " stun=" + _rt.Stun
                                + " overdrive=" + _rt.OverdriveState
                                + " master=" + _masterEnabled
                                + " online=" + (on.HasValue ? on.Value.ToString() : "?")
                                + " host=" + hostNow
                                + " sba=removed");
                        }
                        catch { }
                    if (false) { }
                        lock (_lock) { _scaledActors.Clear(); _initHp.Clear(); _scaledHp.Clear(); _hpWaitLogged.Clear(); _hpDiagLogged.Clear(); _hpInitLogCount = 0; _stunRsiLogged = false; _stunRsiBadLogged = false; _restoredActors.Clear(); }
                        
                    }
                    long elapsedMs = Environment.TickCount64 - _taskStartTicks;
                    if (_masterEnabled && !_resolverAnyPatched && _enable && (_isRandomQuest || _overrideNormal) && qid != _targetQuestId && (qid == _entryQid || qid == 0x00F00000 || _isRandomQuest))
                    {
                        byte[] target = BitConverter.GetBytes(_targetQuestId);
                        bool w = WriteProcessMemory(_process, (IntPtr)(qm + QuestIdOffset), target, 4, out int wrote);
                        Log("FORCE 0x" + qid.ToString("X8") + " -> 0x" + _targetQuestId.ToString("X8") + " ok=" + w + " t=" + elapsedMs + "ms");
                    }
                    // 随机任务替换后 qid 会变（F00000 -> 真任务），每轮重算一次昏厥冷却/积累档
                    double scdNow = _masterEnabled ? GetStunCooldownMultiplier(qid) : 1.0;
                    if (Math.Abs(scdNow - _stunCdCached) > 0.001) { _stunCdCached = scdNow; ApplyStunCooldown(scdNow); }
                    double sgNow = _masterEnabled ? EffectiveStunSlotMultiplier() / 100.0 : 1.0;
                    if (Math.Abs(sgNow - _stunGainCached) > 0.001) { _stunGainCached = sgNow; }   // 由 TryApplyAtkBuff 按新百分比补挂 134 buff
                    // boss 出招冷却：每轮复查倍率（配置热改立刻生效），k=1 时 CoolTick 直接返回、不碰内存
                    double bcNow = _masterEnabled ? GetBossCoolMultiplier(qid) : 1.0;
                    if (Math.Abs(bcNow - _bossCoolApplied) > 0.001)
                    {
                        _bossCoolApplied = bcNow;
                        _coolNextTick = 0;
                        _coolLastSummary = 0;
                        Log("BOSSCOOL RATE | k=" + bcNow.ToString("0.00"));
                    }
                    if (Math.Abs(_bossCoolApplied - 1.0) >= 0.001) { try { CoolTick(_bossCoolApplied); } catch { } }
                }
                else
                {
                    if (_taskStartTicks != 0)
                    {
                        int scaledN = 0;
                        lock (_lock) { scaledN = _scaledHp.Count; }
                        Log("TASK END | scaledActors=" + scaledN + " stunCaps=" + _stunCaps.Count + " atkBuff=" + _atkBuffMult + " stunCd=" + _stunCdCached);
                        _stunCdCached = 1.0;
                        ApplyStunCooldown(1.0); // 任务结束：还原昏厥冷却（只在任务内修改）
                        _stunGainCached = 1.0;
                        ApplyStunGain(1.0);     // 任务结束：还原昏厥积累倍率
                        ApplyOdRate(1.0, 1.0);  // 任务结束：还原 OD/破防倍率
                        // 任务结束：boss 出招冷却停手（remaining 自己走完，不需要还原）
                        _bossCoolApplied = 1.0;
                        _coolNextTick = 0;
                        lock (_lock) { _coolManagers.Clear(); _coolScanLogged.Clear(); }
                        Log("BOSSCOOL STOP | writes=" + _coolWrites);
                    }
                    try { _drop?.Restore(); } catch { }
                    _taskStartTicks = 0;
                    _entryQid = 0;
                    lock (_lock) { _scaledActors.Clear(); _initHp.Clear(); _scaledHp.Clear(); _hpWaitLogged.Clear(); _hpDiagLogged.Clear(); _hpInitLogCount = 0; _stunRsiLogged = false; _stunRsiBadLogged = false; _restoredActors.Clear(); }
                }

                if (qid != _lastQid)
                {
                    _lastQid = qid;
                    if (qid == 0 && _sharedTargetMode != 0) { try { WriteMem(_sharedTargetMode + 4, BitConverter.GetBytes(0u)); } catch { } }
                    _atkBuffMult = _masterEnabled ? GetDamageMultiplier(qid) * (_rt.MonsterDamage > 0 ? _rt.MonsterDamage : 1.0) : 1.0;
                    ApplyMonsterDamage(1.0); // 怪物伤害已改走攻击 UP buff（房主广播给客机），代码注入恒还原
                    ApplyOdRate(_masterEnabled ? GetOdRateMultiplier(qid) : 1.0, _masterEnabled ? GetBreakDamageMultiplier(qid) : 1.0); // OD/破防：qid 变化时应用/还原
                    lock (_buffedActors) { _buffedActors.Clear(); _stunBuffActors.Clear(); }
                    if (_isRandomQuest && qid >= 0x00400000u && qid <= 0x00410000u && !_resolvedScanned)
                    {
                        _resolvedScanned = true;
                        try { DebugScanDword(qid, "resolved"); } catch { }
                    }
                    Log("QuestId = 0x" + qid.ToString("X8") + " target=0x" + _targetQuestId.ToString("X8") + " atkBuff=" + _atkBuffMult);
                }

                // HUD 覆盖层：每 3 次轮询（约 90ms）刷新一次
                if (count % 3 == 0) UpdateHud(qid);
            }
            catch (Exception ex)
            {
                Log("poll exception: " + ex.Message);
            }
        }

        private RewardDrop _drop;

        // ══════════ HUD 数据输出：写文件给独立进程显示 ══════════
        private static readonly string HudDataPath = Path.Combine(UserDir, "hud.json");
        // 默认开启文件模式（独立 HUD 进程读这个文件）；设 GBFR_QUEST_HUD_OFF=1 可关闭
        private static readonly bool _hudFileMode = Environment.GetEnvironmentVariable("GBFR_QUEST_HUD_OFF") != "1";

        private void UpdateHud(uint qid)
        {
            try
            {
                if (!HudOverlay.IsRunning && !_hudFileMode) return;

                // 收集所有大型目标（按血量上限降序，最多取 4 个）
                var list = new System.Collections.Generic.List<(long actor, ulong cur, ulong max)>();
                lock (_lock)
                {
                    int n = 0;
                    foreach (var kv in _initHp)
                    {
                        if (n++ > 200) break;
                        long actor = kv.Key;
                        byte[] hp = ReadMem(actor + HpOffset, 16);
                        if (hp == null) continue;
                        ulong cur = BitConverter.ToUInt64(hp, 0);
                        ulong max = BitConverter.ToUInt64(hp, 8);
                        if (cur == 0 || max == 0 || max < 10000UL) continue;
                        list.Add((actor, cur, max));
                    }
                }
                list.Sort((a, b) => b.max.CompareTo(a.max));
                // 过滤：只保留血量上限 >= 最大目标 10% 的（滤掉试炼剑/小怪这类机制物件）
                if (list.Count > 0)
                {
                    ulong biggest = list[0].max;
                    if (biggest > 0)
                    {
                        ulong floor = biggest / 10;
                        int keep = 0;
                        for (int k = 0; k < list.Count; k++)
                        {
                            if (list[k].max >= floor) { list[keep] = list[k]; keep++; }
                        }
                        if (keep < list.Count) list.RemoveRange(keep, list.Count - keep);
                    }
                }
                int take = Math.Min(4, list.Count);

                // 进程内 HUD（实验性，默认关）
                if (HudOverlay.IsRunning)
                {
                    if (take == 0)
                    {
                        HudOverlay.SetLines(qid != 0 ? ("任务 0x" + qid.ToString("X6")) : null, "等待大型目标出现…", null);
                    }
                    else
                    {
                        var l2 = new System.Text.StringBuilder();
                        var l3 = new System.Text.StringBuilder();
                        for (int i = 0; i < take; i++)
                        {
                            var (_, c, m) = list[i];
                            double pc = m > 0 ? (c * 100.0 / m) : 0.0;
                            string line = "#" + (i + 1) + "  " + FmtHp(c) + " / " + FmtHp(m) + " (" + pc.ToString("0.0") + "%)";
                            if (i == 0) l2.Append(line);
                            else if (i == 1) l3.Append(line);
                        }
                        HudOverlay.SetLines(qid != 0 ? ("任务 0x" + qid.ToString("X6")) : null,
                                            l2.Length > 0 ? l2.ToString() : null,
                                            l3.Length > 0 ? l3.ToString() : null);
                    }
                }

                // 文件模式：给独立 HUD 进程读（bosses 数组）
                if (_hudFileMode)
                {
                    var sb = new System.Text.StringBuilder(768);
                    sb.Append("{\"qid\":\"").Append(qid.ToString("X6")).Append("\",");
                    sb.Append("\"n\":").Append(take).Append(',');
                    sb.Append("\"ts\":").Append(Environment.TickCount64).Append(',');
                    sb.Append("\"bosses\":[");
                    for (int i = 0; i < take; i++)
                    {
                        var (actor, c, m) = list[i];
                        double pc = m > 0 ? (c * 100.0 / m) : 0.0;
                        string nm = null;
                        int bar = 1, bars = 1;
                        string curPh = null, nextPh = null;
                        double nextHp = 0, toNext = 0;
                        uint tid = 0;
                        int mode = -1;
                        long? odg = null;
                        double odPct = -1;
                        double odDist = double.NaN;
                        int odDistMode = -1;
                        try
                        {
                            lock (_lock)
                            {
                                if (!_actorTypeCache.TryGetValue(actor, out tid))
                                {
                                    tid = GetActorTypeId(actor);
                                    _actorTypeCache[actor] = tid;
                                }
                            }
                            nm = LookupEnemyName(tid);
                            if (string.IsNullOrEmpty(nm))
                            {
                                LoadQuestTargets();
                                nm = LookupQuestTarget(qid);
                            }
                            LoadBossPhases();
                            mode = GetEnemyMode(actor);
                            odg = GetOdGauge();
                            bars = GetBossBars(tid);
                            bar = bars > 1 ? TrackBar(actor, tid, qid, pc, bars) : 1;
                            ComputePhase(tid, qid, pc, mode, bar, out curPh, out nextPh, out nextHp, out toNext);
                            // OD 距离：用「基准血量 - odEnter」算阈值（第一次 100-15=85），
                            // 进 OD 后改成「进 OD 时血量 - odBreak」的破防距离
                            double odEnterPct = GetOdEnterPct(tid);
                            double odBreakPct = GetOdBreakPct(tid);
                            if (odEnterPct > 0)
                            {
                                (double baseline, double odStart, int lastMode) tr = _odTrack.TryGetValue(actor, out var t0) ? t0 : (100.0, 100.0, -1);
                                if (tr.lastMode != mode)
                                {
                                    if (mode == 1) tr.odStart = pc;              // 0/2/未知 -> OD：记录进 OD 血量
                                    else if (tr.lastMode == 1) tr.baseline = pc; // OD -> 非 OD：重置基准
                                    tr.lastMode = mode;
                                    _odTrack[actor] = tr;
                                }
                                if (mode == 1 && odBreakPct > 0)
                                {
                                    odDist = pc - (tr.odStart - odBreakPct);   // 距破防
                                    odDistMode = 1;
                                }
                                else
                                {
                                    odDist = pc - (tr.baseline - odEnterPct);  // 距 OD
                                    odDistMode = 0;
                                }
                            }
                            // OD 条进度：黄条累计值 / (odEnter% × 最大血量)
                            double odEnter = GetOdEnterPct(tid);
                            if (odg.HasValue && odEnter > 0 && m > 0)
                            {
                                double threshold = odEnter / 100.0 * m;
                                if (threshold > 0)
                                {
                                    odPct = odg.Value * 100.0 / threshold;
                                    if (odPct < 0) odPct = 0;
                                    if (odPct > 999) odPct = 999;
                                }
                            }
                        }
                        catch { }
                        if (i > 0) sb.Append(',');
                        sb.Append("{\"c\":").Append(c)
                          .Append(",\"m\":").Append(m)
                          .Append(",\"p\":").Append(pc.ToString("0.0"))
                          .Append(",\"cs\":\"").Append(FmtHp(c))
                          .Append("\",\"ms\":\"").Append(FmtHp(m))
                          .Append("\",\"n\":\"").Append(nm ?? "")
                          .Append("\",\"ph\":\"").Append(curPh ?? "")
                          .Append("\",\"np\":\"").Append(nextPh ?? "")
                          .Append("\",\"nh\":").Append(nextHp.ToString("0.0"))
                          .Append(",\"tn\":").Append(toNext.ToString("0.0"))
                          .Append(",\"mo\":").Append(mode)
                          .Append(",\"og\":").Append(odg.HasValue ? odg.Value.ToString() : "null")
                          .Append(",\"odp\":").Append(odPct.ToString("0.0"))
                          .Append(",\"odd\":").Append(double.IsNaN(odDist) ? "null" : odDist.ToString("0.0"))
                          .Append(",\"odm\":").Append(odDistMode)
                          .Append(",\"bar\":").Append(bar)
                          .Append(",\"bars\":").Append(bars)
                          .Append("}");
                    }
                    sb.Append("]}");
                    string tmp = HudDataPath + ".tmp";
                    File.WriteAllText(tmp, sb.ToString(), System.Text.Encoding.UTF8);
                    File.Copy(tmp, HudDataPath, true);
                    File.Delete(tmp);
                }
            }
            catch { }
        }

        /// <summary>血量简化单位：亿 / 万</summary>
        private static string FmtHp(ulong v)
        {
            if (v >= 100000000UL) return (v / 100000000.0).ToString("0.00") + "亿";
            if (v >= 10000UL) return (v / 10000.0).ToString("0.00") + "万";
            return v.ToString();
        }

        // ══════════ 敌人名字表（来自 GBFR Logs 的 lang/*/enemies.json） ══════════
        // 格式: { "0c9d3c34": { "key": "EM2300", "text": "伊德" }, ... }
        // 键 = enemy 哈希（8 位十六进制），GBFR Logs 的 primary_target 就是它的十进制形式。
        // 按界面语言（RuntimeConfig.Language）选表；语言变化时自动重载。
        private static System.Collections.Generic.Dictionary<uint, string> _enemyNames;
        private static string _enemyNamesLang;
        private static readonly System.Collections.Generic.HashSet<long> _enemyScannedActors = new System.Collections.Generic.HashSet<long>();
        private static readonly System.Collections.Generic.Dictionary<long, uint> _actorTypeCache = new System.Collections.Generic.Dictionary<long, uint>();

        private void LoadEnemyNames()
        {
            string lang = (_rt != null && !string.IsNullOrEmpty(_rt.Language)) ? _rt.Language : "zh";
            if (_enemyNames != null && _enemyNamesLang == lang) return;
            _enemyNamesLang = lang;
            _enemyNames = new System.Collections.Generic.Dictionary<uint, string>();
            string file = lang switch
            {
                "en" => "enemies_en.json",
                "jp" => "enemies_jp.json",
                _ => "enemies_zh-CN.json",
            };
            try
            {
                string p = Path.Combine(UserDir, file);
                if (!File.Exists(p)) return;
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!uint.TryParse(prop.Name, System.Globalization.NumberStyles.HexNumber, null, out uint h)) continue;
                    if (prop.Value.TryGetProperty("text", out var t))
                    {
                        string s = t.GetString();
                        if (!string.IsNullOrEmpty(s)) _enemyNames[h] = s;
                    }
                }
                Log("ENEMY_NAMES | lang=" + lang + " loaded " + _enemyNames.Count + " entries (" + file + ")");
            }
            catch { }
        }

        // ══════════ Boss 阶段表（血量阈值 -> 阶段名，用于 HUD 显示"当前/下一阶段"） ══════════
        private static System.Collections.Generic.Dictionary<uint, BossPhaseInfo> _bossPhases;
        private static string _bossPhasesStamp;

        private sealed class BossPhase
        {
            public double Hp { get; set; }
            /// <summary>该阶段属于第几条血条（1 起；单血条 boss 全是 1）。</summary>
            public int Bar { get; set; } = 1;
            /// <summary>阶段状态（如「不可攻击」「隐藏」「高减伤」），非空时 HUD 显示为 名字·状态。</summary>
            public string State { get; set; }
            public string Name { get; set; }
            /// <summary>该阶段分 OD/非 OD 去向时的 OD 状态名（HUD 显示 "OD名/非OD名"）。</summary>
            public string OdName { get; set; }
            public string NonOdName { get; set; }
        }

        private sealed class BossPhaseInfo
        {
            public string Name { get; set; }
            /// <summary>总血条数（默认 1；世界 = 2）。只有 &gt; 1 才启用血条切换跟踪。</summary>
            public int Bars { get; set; } = 1;
            /// <summary>按任务 ID（6 位十六进制）区分的覆盖表：同一个 boss 在不同任务里机制不同时用。</summary>
            public System.Collections.Generic.Dictionary<string, BossPhaseInfo> Quests { get; set; }
            /// <summary>非 OD 时累计打掉多少 % 最大血量会进入 OD（无尽路西法 15）。0 = 未知。</summary>
            public double OdEnter { get; set; }
            /// <summary>OD 状态下再打掉多少 % 最大血量会破防（无尽路西法 25）。</summary>
            public double OdBreak { get; set; }
            public System.Collections.Generic.List<BossPhase> Phases { get; set; } = new System.Collections.Generic.List<BossPhase>();
        }

        /// <summary>把一段 boss 配置（顶层条目，或 quests 里的某个覆盖项）解析成 BossPhaseInfo。</summary>
        private BossPhaseInfo ParseBossInfo(System.Text.Json.JsonElement el)
        {
            var info = new BossPhaseInfo();
            if (el.TryGetProperty("name", out var nmEl)) info.Name = nmEl.GetString();
            if (el.TryGetProperty("odEnter", out var oeEl)) info.OdEnter = oeEl.GetDouble();
            if (el.TryGetProperty("odBreak", out var obEl)) info.OdBreak = obEl.GetDouble();
            if (el.TryGetProperty("bars", out var barsEl))
            {
                int b = barsEl.GetInt32();
                info.Bars = b < 1 ? 1 : (b > 3 ? 3 : b);
            }
            if (el.TryGetProperty("phases", out var phArr) && phArr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var ph in phArr.EnumerateArray())
                {
                    var bp = new BossPhase();
                    if (ph.TryGetProperty("hp", out var hpEl)) bp.Hp = hpEl.GetDouble();
                    if (ph.TryGetProperty("name", out var nEl)) bp.Name = nEl.GetString();
                    if (ph.TryGetProperty("odName", out var odEl)) bp.OdName = odEl.GetString();
                    if (ph.TryGetProperty("nonOdName", out var nodEl)) bp.NonOdName = nodEl.GetString();
                    if (ph.TryGetProperty("state", out var stEl)) bp.State = stEl.GetString();
                    if (ph.TryGetProperty("bar", out var barEl))
                    {
                        int pb = barEl.GetInt32();
                        bp.Bar = pb < 1 ? 1 : (pb > 3 ? 3 : pb);
                    }
                    if (bp.Hp > 0 && !string.IsNullOrEmpty(bp.Name)) info.Phases.Add(bp);
                }
                // 先按血条号升序、再按血量降序（ComputePhase 依赖这个顺序）
                info.Phases.Sort((a, b) =>
                {
                    int c = a.Bar.CompareTo(b.Bar);
                    return c != 0 ? c : b.Hp.CompareTo(a.Hp);
                });
            }
            if (el.TryGetProperty("quests", out var qs) && qs.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                var dict = new System.Collections.Generic.Dictionary<string, BossPhaseInfo>();
                foreach (var q in qs.EnumerateObject())
                {
                    var oq = ParseBossInfo(q.Value);
                    if (oq.Phases.Count > 0) dict[q.Name.ToUpperInvariant()] = oq;
                }
                if (dict.Count > 0) info.Quests = dict;
            }
            return info;
        }

        private void LoadBossPhases()
        {
            string p = Path.Combine(UserDir, "boss_phases.json");
            try
            {
                if (!File.Exists(p))
                {
                    _bossPhases = null;
                    return;
                }
                string stamp = File.GetLastWriteTimeUtc(p).Ticks.ToString();
                if (_bossPhases != null && _bossPhasesStamp == stamp) return;
                _bossPhasesStamp = stamp;
                var map = new System.Collections.Generic.Dictionary<uint, BossPhaseInfo>();
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.StartsWith("_")) continue;
                    if (!uint.TryParse(prop.Name, System.Globalization.NumberStyles.HexNumber, null, out uint h)) continue;
                    var info = ParseBossInfo(prop.Value);

                }
                _bossPhases = map;
                Log("BOSS_PHASES | loaded " + map.Count + " boss entries");
            }
            catch { }
        }

        /// <summary>
        /// 根据血量百分比算当前阶段 / 下一阶段 / 还差多少。
        /// 规则：同一血条内 phases 按血量降序；当前阶段 = 该血条上最后一个 hp >= pct 的；
        /// 若还没跌破本血条最高阈值（pct 高于它），当前=null、下一=最高阈值那一档。
        /// bar = 当前是第几条血条（多血条 boss 用，单血条传 1 行为不变）。
        /// </summary>
        private void ComputePhase(uint typeId, uint qid, double pct, int mode, int bar,
            out string curPhase, out string nextPhase, out double nextHp, out double toNext)
        {
            curPhase = null; nextPhase = null; nextHp = 0; toNext = 0;
            if (_bossPhases == null || typeId == 0) return;
            if (!_bossPhases.TryGetValue(typeId, out var info) || info.Phases.Count == 0) return;
            // 任务覆盖：同一个 boss 在别的任务里机制不同（例如 40B313 路西法 vs 其它版本）时用 quests 里那套
            if (info.Quests != null && qid != 0 && info.Quests.TryGetValue(qid.ToString("X6"), out var ovr))
                info = ovr;

            var ws = info.Phases;
            int curIdx = -1, firstIdx = -1;
            for (int i = 0; i < ws.Count; i++)
            {
                if (ws[i].Bar != bar) continue;      // 只算当前这条血条上的阶段
                if (firstIdx < 0) firstIdx = i;
                if (ws[i].Hp >= pct) curIdx = i;
            }
            if (firstIdx < 0) return;                // 这条血条没配阶段

            string DisplayName(BossPhase bp)
            {
                bool hasBranch = !string.IsNullOrEmpty(bp.OdName) && !string.IsNullOrEmpty(bp.NonOdName);
                string nm;
                if (!hasBranch) nm = bp.Name;
                else if (mode == 1) nm = bp.OdName;          // Overdrive
                else if (mode >= 0) nm = bp.NonOdName;       // Normal/Break/其他已知值
                else nm = bp.OdName + "/" + bp.NonOdName;    // 读不到 mode：两个都显示
                if (!string.IsNullOrEmpty(bp.State)) nm += "·" + bp.State;   // 阶段状态：不可攻击 / 高减伤 …
                return nm;
            }
            if (curIdx < 0)
            {
                // 血量还在本血条最高阈值之上：下一阶段 = 本血条最高阈值
                nextPhase = DisplayName(ws[firstIdx]);
                nextHp = ws[firstIdx].Hp;
                toNext = pct - nextHp;
            }
            else
            {
                curPhase = DisplayName(ws[curIdx]);
                for (int j = curIdx + 1; j < ws.Count; j++)
                {
                    if (ws[j].Bar != bar) continue;
                    nextPhase = DisplayName(ws[j]);
                    nextHp = ws[j].Hp;
                    toNext = pct - nextHp;
                    break;
                }
            }
        }

        // ══════════ 敌人 OD 状态读取（照搬 villith/relink-logs battle.rs） ══════════
        // 组件链：actor(+0xC0) 是一个 std::map<u32, ptr>（组件表），
        // 按「敌人模式组件的静态初始化类型 ID」查表 → component+0x10 = mode。
        // mode: 0=Normal 1=Overdrive 2=Break（3~5 未命名）。
        private const long EmModeComponentTypeRva = 0x7cb850c;   // 2.1.1（2.0.6: 0x7bb908c）
        private const int EmModeOffset = 0x10;
        private const uint EmModeLimit = 6;

        /// <summary>MSVC std::map&lt;u32, ptr&gt; 查找（红黑树）。节点：left@+0x00 right@+0x10 is_nil@+0x19 key@+0x20 value@+0x28。</summary>
        private long GameStdMapFind(long map, uint key)
        {
            try
            {
                long head = ReadPtr64(map + 0x10);
                if (head == 0) return 0;
                long node = ReadPtr64(head + 0x08);
                if (node == 0) return 0;
                long best = head;
                for (int i = 0; i < 64; i++)
                {
                    byte[] nb = ReadMem(node + 0x18, 4);
                    if (nb == null) return 0;
                    if (((BitConverter.ToUInt32(nb, 0) >> 8) & 0xFF) != 0) break;   // is_nil
                    byte[] kb = ReadMem(node + 0x20, 4);
                    if (kb == null) return 0;
                    if (key <= BitConverter.ToUInt32(kb, 0))
                    {
                        best = node;
                        node = ReadPtr64(node + 0x00);
                    }
                    else
                    {
                        node = ReadPtr64(node + 0x10);
                    }
                    if (node == 0) return 0;
                }
                if (best != head)
                {
                    byte[] bk = ReadMem(best + 0x20, 4);
                    if (bk != null && BitConverter.ToUInt32(bk, 0) <= key)
                        return ReadPtr64(best + 0x28);
                }
            }
            catch { }
            return 0;
        }

        /// <summary>读敌人当前战斗模式：0=Normal 1=Overdrive 2=Break；返回 -1 表示读不到。</summary>
        private int GetEnemyMode(long actor)
        {
            try
            {
                // 类型 ID 由 C++ 静态初始化赋号：guard 在 +4（0=未初始化, -1=进行中, 0x8000xxxx=就绪）
                byte[] gb = ReadMem(_base + EmModeComponentTypeRva + 4, 4);
                if (gb == null) return -1;
                uint guard = BitConverter.ToUInt32(gb, 0);
                if (guard == 0 || guard == 0xFFFFFFFF) return -1;
                byte[] tb = ReadMem(_base + EmModeComponentTypeRva, 4);
                if (tb == null) return -1;
                uint typeId = BitConverter.ToUInt32(tb, 0);

                long comp = GameStdMapFind(actor + 0xC0, typeId);
                if (comp == 0) return -1;
                byte[] mb = ReadMem(comp + EmModeOffset, 4);
                if (mb == null) return -1;
                uint mode = BitConverter.ToUInt32(mb, 0);
                if (mode >= EmModeLimit) return -1;
                return (int)mode;
            }
            catch { return -1; }
        }

        // ══════════ 任务讨伐目标名（quest id -> 目标文本，来自任务 baseinfo 的 targetDispInfo） ══════════
        private static System.Collections.Generic.Dictionary<string, string> _questTargets;
        private static string _questTargetsStamp;

        private void LoadQuestTargets()
        {
            string p = Path.Combine(UserDir, "任务目标.json");
            try
            {
                if (!File.Exists(p)) { _questTargets = null; return; }
                string stamp = File.GetLastWriteTimeUtc(p).Ticks.ToString();
                if (_questTargets != null && _questTargetsStamp == stamp) return;
                _questTargetsStamp = stamp;
                var map = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.StartsWith("_")) continue;
                    string pick = null;
                    if (prop.Value.TryGetProperty("ct", out var ctEl)) pick = ctEl.GetString();
                    if (string.IsNullOrWhiteSpace(pick) && prop.Value.TryGetProperty("en", out var enEl)) pick = enEl.GetString();
                    if (!string.IsNullOrWhiteSpace(pick)) map[prop.Name] = pick;
                }
                _questTargets = map;
                Log("QUEST_TARGETS | loaded " + map.Count + " entries");
            }
            catch { }
        }

        /// <summary>查任务的讨伐目标名（模板 "{enemy}" 替换为「敌方」）。</summary>
        private string LookupQuestTarget(uint qid)
        {
            if (_questTargets == null || qid == 0) return null;
            string key = qid.ToString("X6");
            if (_questTargets.TryGetValue(key, out string t))
            {
                if (!string.IsNullOrEmpty(t) && t.Contains("{enemy}")) t = t.Replace("{enemy}", "敌方");
                return t;
            }
            return null;
        }

        /// <summary>取某 boss 的破防阈值（OD 状态下打多少 % 最大血量破防）；0 表示未知。</summary>
        private double GetOdBreakPct(uint typeId)
        {
            try
            {
                if (_bossPhases != null && _bossPhases.TryGetValue(typeId, out var info)) return info.OdBreak;
            }
            catch { }
            return 0;
        }

        /// <summary>取某 boss 的 OD 进入阈值（% 最大血量）；0 表示未知。</summary>
        private double GetOdEnterPct(uint typeId)
        {
            try
            {
                if (_bossPhases != null && _bossPhases.TryGetValue(typeId, out var info)) return info.OdEnter;
            }
            catch { }
            return 0;
        }

        /// <summary>取某 boss 的总血条数（配置里没写就是 1）。</summary>
        private int GetBossBars(uint typeId)
        {
            try
            {
                if (_bossPhases != null && _bossPhases.TryGetValue(typeId, out var info))
                {
                    int b = info.Bars;
                    if (b < 1) b = 1;
                    if (b > 3) b = 3;
                    return b;
                }
            }
            catch { }
            return 1;
        }

        private sealed class BossBarState
        {
            /// <summary>这条状态属于哪个任务（任务一变就重置，防 actor 指针复用误判）。</summary>
            public uint Qid;
            /// <summary>当前第几条血条（1 起）。</summary>
            public int Bar = 1;
            /// <summary>这条血条上见过的最低血量百分比（用于判断"打空了"）。</summary>
            public double MinPct = 999;
        }

        /// <summary>actor -> 血条状态。</summary>
        private static readonly System.Collections.Generic.Dictionary<long, BossBarState> _barTrack
            = new System.Collections.Generic.Dictionary<long, BossBarState>();
        /// <summary>类型哈希 -> (任务ID, 已到第几条, 最后更新 tick)：过场后 actor 重建时继承进度。</summary>
        private static readonly System.Collections.Generic.Dictionary<uint, (uint Qid, int Bar, long Ticks)> _barTypeTrack
            = new System.Collections.Generic.Dictionary<uint, (uint Qid, int Bar, long Ticks)>();

        /// <summary>
        /// 多血条 Boss（当前只有世界）的"第几条血条"跟踪。判定故意做得很保守：
        /// 本条血条血量先跌到 ≤5%（打空），随后回到 ≥95%（游戏重开一条血）才 +1；
        /// 另外同任务、同类型、5 分钟内已经进到第 N 条的，新 actor 直接继承 N
        /// （防止过场时 actor 被销毁重建、指针变了导致计数归零）。
        /// 只有配置里 bars &gt; 1 的 boss 才会调用它，单血条 boss 完全不受影响。
        /// </summary>
        private int TrackBar(long actor, uint typeId, uint qid, double pct, int bars)
        {
            BossBarState st;
            if (!_barTrack.TryGetValue(actor, out st) || st.Qid != qid)
            {
                st = new BossBarState { Qid = qid };
                if (_barTypeTrack.TryGetValue(typeId, out var tb) && tb.Qid == qid
                    && tb.Bar > 1 && (Environment.TickCount64 - tb.Ticks) < 300000)
                {
                    st.Bar = Math.Min(bars, tb.Bar);
                    st.MinPct = pct;
                    Log("BAR_INHERIT | actor=0x" + actor.ToString("X") + " tid=0x" + typeId.ToString("X8")
                        + " bar=" + st.Bar + "/" + bars);
                }
                _barTrack[actor] = st;
            }
            if (st.Bar < bars && pct >= 95 && st.MinPct <= 5)
            {
                st.Bar++;
                st.MinPct = pct;
                Log("BAR_SWITCH | actor=0x" + actor.ToString("X") + " tid=0x" + typeId.ToString("X8")
                    + " bar=" + st.Bar + "/" + bars + " pct=" + pct.ToString("0.0"));
            }
            if (pct < st.MinPct) st.MinPct = pct;
            _barTypeTrack[typeId] = (qid, st.Bar, Environment.TickCount64);
            return st.Bar;
        }

        /// <summary>每个 boss 的 OD 状态跟踪：基准血量%（上次重置点）、进 OD 时血量%、上次 mode。</summary>
        private static readonly System.Collections.Generic.Dictionary<long, (double baseline, double odStart, int lastMode)> _odTrack
            = new System.Collections.Generic.Dictionary<long, (double baseline, double odStart, int lastMode)>();

        /// <summary>
        /// 读黄条（OD 条）当前值：cave 里记录的黄条对象指针（_odrMultMem+32）→ [rcx+0x18]。
        /// cave 在 ApplyOdRate 里常驻安装（倍率 1.0 也不还原），所以这里只要有 hook 就能读。
        /// 返回 null 表示暂不可用。
        /// </summary>
        private long? GetOdGauge()
        {
            try
            {
                if (!_odrHooked || _odrMultMem == 0) return null;
                byte[] rb = ReadMem(_odrMultMem + 32, 8);
                if (rb == null) return null;
                long rcx = BitConverter.ToInt64(rb, 0);
                if (rcx <= 0) return null;
                byte[] vb = ReadMem(rcx + 0x18, 8);
                if (vb == null) return null;
                return BitConverter.ToInt64(vb, 0);
            }
            catch { return null; }
        }

        /// <summary>
        /// 读 actor 的类型哈希（enemy id），做法照搬 villith/relink-logs：
        /// 调 actor vtable +0x58 槽位的 GetEntityHashID(actor, &mut u32)。
        /// 返回 0 表示读取失败（vtable/函数指针无效）。
        /// </summary>
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void GetEntityHashIdFn(IntPtr actor, out uint typeId);

        private uint GetActorTypeId(long actor)
        {
            try
            {
                long vt = ReadPtr64(actor);
                if (vt == 0) return 0;
                long fn = ReadPtr64(vt + 0x58);
                if (fn == 0) return 0;
                var f = Marshal.GetDelegateForFunctionPointer<GetEntityHashIdFn>((IntPtr)fn);
                f((IntPtr)actor, out uint id);
                return id;
            }
            catch { return 0; }
        }

        /// <summary>用类型哈希查敌人名字表（enemies.json）。</summary>
        private string LookupEnemyName(uint typeId)
        {
            if (_enemyNames == null || _enemyNames.Count == 0) return null;
            return _enemyNames.TryGetValue(typeId, out string n) ? n : null;
        }

        /// <summary>
        /// 诊断：在 actor 附近内存里找「能对上 enemies.json 的值」，用来定位 enemy 哈希的真实偏移。
        /// 只对每个 actor 扫一次，日志里打 ENEMY_HASH_FOUND。
        /// </summary>
        private void ScanActorForEnemyHash(long actor)
        {
            if (_enemyNames == null || _enemyNames.Count == 0) return;
            try
            {
                for (long off = 0; off < 0x4000; off += 0x1000)
                {
                    byte[] chunk = ReadMem(actor + off, 0x1000);
                    if (chunk == null) continue;
                    for (int i = 0; i + 4 <= chunk.Length; i += 4)
                    {
                        uint v = BitConverter.ToUInt32(chunk, i);
                        if (v == 0) continue;
                        if (_enemyNames.TryGetValue(v, out string name))
                        {
                            Log("ENEMY_HASH_FOUND | actor=0x" + actor.ToString("X") + " offset=+0x" + (off + i).ToString("X") + " hash=0x" + v.ToString("X8") + " name=" + name);
                        }
                    }
                }
            }
            catch { }
        }

        private void Log(string message)
        {
            try
            {
                lock (_lock)
                {
                    File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
                }
            }
            catch { }
        }

        public void Start(IModLoaderV1 loaderApi) { }
        public void Suspend() { }
        public void Resume() { }
        public void Unload() { }
        public bool CanUnload() => false;
        public bool CanSuspend() => false;
        public Action Disposing { get; }
    }
}
