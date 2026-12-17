using Google.Protobuf.WellKnownTypes;
using InfiniteTool.GameInterop.EngineDataTypes;
using InfiniteTool.GameInterop.Internal;
using Microsoft.Extensions.Logging;
using PropertyChanged;
using Superintendent.Core;
using Superintendent.Core.Native;
using Superintendent.Core.Remote;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace InfiniteTool.GameInterop
{
    [AddINotifyPropertyChangedInterface]
    public class CheckpointData
    {
        public CheckpointData(string levelName, TimeSpan gameTime, byte[] checkpointData, string filename)
        {
            this.LevelName = levelName;
            this.GameTime = gameTime;
            this.Data = checkpointData;
            this.Filename = filename;
        }

        public string LevelName { get; set; }
        public TimeSpan GameTime { get; set; }
        public byte[] Data { get; set; }
        public string Filename { get; set; }
    }

    [AddINotifyPropertyChangedInterface]
    public class GameInstance : IDisposable
    {
        private const string LatestVersion = "6.10021.12835.0";
        private readonly IOffsetProvider offsetProvider;
        private readonly ILogger<GameInstance> logger;
        private InfiniteOffsets offsets = new InfiniteOffsets();
        public InfiniteOffsets.Client Engine { get; private set; }
        private ArenaAllocator allocator;
        private Dictionary<InfiniteMap, nint> scenarioStringLocations = new();

        public InfiniteOffsets GetCurrentOffsets() => offsets;

        public int ProcessId { get; private set; }

        public RpcRemoteProcess RemoteProcess { get; private set; }
        private IGeneratedUtilities Utilities;

        public Vector3 PlayerPosition { get; private set; }

        private (IntPtr handle, ThreadBasicInformation tinfo, TEB teb) mainThread = (IntPtr.Zero, default, default);
        private nint CheckpointFlagAddress;
        private nint RevertFlagOffset;
        private nint PlayerDatumAddress;

        public event EventHandler<EventArgs>? OnAttach;
        public event EventHandler<EventArgs>? BeforeDetach;

        public GameInstance(IOffsetProvider offsetProvider, ILogger<GameInstance> logger)
        {
            this.offsetProvider = offsetProvider;
            this.logger = logger;
            this.RemoteProcess = new RpcRemoteProcess();
        }

        public bool ProbablyIsInGame()
        {
            try
            {
                if (this.offsets.IsInCampaignMenu != null && !Engine.IsInCampaignMenu())
                    return false;

                if (this.offsets.LoadScreenActive != null && Engine.LoadScreenActive())
                    return false;

                if (this.InMainMenu())
                    return false;
            }
            catch { return false; }

            return true;
        }

        public bool InMainMenu()
        {
            if (this.offsets.Level_IsCurrentNameEqual == null || this.offsets.MainMenuScenarioName == 0)
                return false;

            return Engine.Level_IsCurrentNameEqual(this.RemoteProcess.GetBaseOffset() + this.offsets.MainMenuScenarioName);
        }

        public bool InCutscene()
        {
            try
            {
                if (this.offsets.IsInCampaignMenu != null && !Engine.IsInCampaignMenu())
                    return false;

                if (this.offsets.LoadScreenActive != null && Engine.LoadScreenActive())
                    return false;

                //if (Engine.composer_show_scene_is_playing())
                //    return true;

                //if (Engine.cinematic_in_progress())
                //    return true;

                if (this.offsets.InCageFlag.Base == 0)
                {
                    // no cage flag on current patch, but these work fine there
                    return (this.offsets.cinematic_in_progress != null && Engine.cinematic_in_progress())
                        || (this.offsets.composer_show_scene_is_playing != null && Engine.composer_show_scene_is_playing());
                }

                if (Engine.ReadInCageFlag())
                    return true;
            }
            catch { return false; }

            return false;
        }

        public bool IsPaused()
        {
            try
            {
                this.RemoteProcess.ReadAt<GameTimeGlobals>(GetGameTimeGlobalsAddress(), out var timeGlobals);

                return timeGlobals.Suspended != 0;
            }
            catch { }

            return false;
        }

        public bool IsInTacMap()
        {
            var closed = Engine.ReadTacMapClosedFlag();
            return !closed;
        }

        internal async Task TriggerCheckpoint()
        {
            await Operation("Custom Checkpoint", () => Engine.game_save_fast());
        }

        internal async Task TriggerRevert()
        {
            await Operation("Reverting", () =>
            {
                var player = Engine.player_get(0);
                SetCannotTakeDamage(player, true);
                Engine.object_set_shield(player, 1f);
                Engine.game_revert();
            });
        }

        public async Task DoubleRevert()
        {
            await Operation("Double reverting", () =>
            {
                var player = Engine.player_get(0);
                SetCannotTakeDamage(player, true);
                Engine.object_set_shield(player, 1f);
                var cpInfo = Engine.ReadCheckpointInfo();
                cpInfo.CurrentSlot ^= 1;
                Engine.WriteCheckpointInfo(cpInfo);
                Engine.game_revert();
            });
        }

        internal async Task ToggleCheckpointSuppression()
        {
            await Operation("Toggling CP Suppression", () =>
            {
                var cpInfo = Engine.ReadCheckpointInfo();
                cpInfo.SuppressCheckpoints = (byte)(cpInfo.SuppressCheckpoints == 0 ? 1 : 0);
                this.logger.LogInformation("Checkpoint suppresion toggle to {enabled}", cpInfo.SuppressCheckpoints);
                Engine.WriteCheckpointInfo(cpInfo);
                ShowMessage(cpInfo.SuppressCheckpoints == 1
                    ? "   Suppression [ON]"
                    : "   Suppression [OFF]");
            });
        }

        internal bool CheckpointsSuppressed()
        {
            var cpInfo = Engine.ReadCheckpointInfo();
            return cpInfo.SuppressCheckpoints == 1;
        }

        internal async Task ToggleInvuln()
        {
            await Operation("Toggling Invuln", () =>
            {
                var invuln = PlayerIsInvulnerable() ? 0 : 1;
                this.logger.LogInformation($"Invuln requested, val: {invuln}");
                var player = Engine.player_get(0);
                SetCannotTakeDamage(player, invuln == 1);
                ShowMessage($" Invuln [{(invuln == 1 ? "ON" : "OFF")}]");
            });
        }

        internal bool PlayerIsInvulnerable()
        {
            var player = Engine.player_get(0);
            return Engine.Object_GetObjectCannotTakeDamage(player);
        }

        // current patch inlines the wrapper and the HS handler crashes if called directly,
        // so resolve the object ourselves and call the worker (value is inverted)
        private void SetCannotTakeDamage(nint playerId, bool value)
        {
            if (this.offsets.ObjectDatumResolver != 0 && this.offsets.SetCannotTakeDamageWorker != 0)
            {
                var baseOffset = this.RemoteProcess.GetBaseOffset();
                var idAddr = this.allocator.Allocate(sizeof(int));
                this.RemoteProcess.WriteAt<int>(idAddr, (int)playerId);

                var obj = this.RemoteProcess.CallFunctionAt<nint>(baseOffset + this.offsets.ObjectDatumResolver,
                    idAddr, null, null, null, null, null, null, null, null, null, null).Item2;
                if (obj == 0)
                    return;

                this.RemoteProcess.CallFunctionAt<nint>(baseOffset + this.offsets.SetCannotTakeDamageWorker,
                    obj, (nint)(value ? 0 : 1), null, null, null, null, null, null, null, null, null);
                return;
            }

            Engine.Object_SetObjectCannotTakeDamage(playerId, value);
        }

        // same deal as above, the worker takes the flag inverted
        private void SetObjectPhysics(nint objectId, bool physics)
        {
            if (this.offsets.SetObjectPhysicsWorker != 0)
            {
                if ((int)objectId == -1)
                    return;

                this.RemoteProcess.CallFunctionAt<nint>(this.RemoteProcess.GetBaseOffset() + this.offsets.SetObjectPhysicsWorker,
                    objectId, (nint)(physics ? 0 : 1), null, null, null, null, null, null, null, null, null);
                return;
            }

            Engine.object_set_physics(objectId, physics);
        }

        public async Task RestockPlayer()
        {
            await Operation("Restocking player", () =>
            {
                var player = Engine.player_get(0);
                Engine.Unit_RefillAmmo(player);

                if (this.offsets.Unit_RefillGrenades != null)
                {
                    Engine.Unit_RefillGrenades(player, 1);
                    Engine.Unit_RefillGrenades(player, 2);
                    Engine.Unit_RefillGrenades(player, 3);
                    Engine.Unit_RefillGrenades(player, 4);
                }
            });
        }

        // collectibleStateEnum.collected
        private const byte CollectibleCollected = 10;

        public async Task UnlockAllEquipment()
        {
            await Operation("Unlocking All Equipment", () =>
            {
                var stringAddr = this.allocator.Allocate(8);
                var resultAddr = this.allocator.Allocate(8);

                var valAddr = this.allocator.Allocate(1);

                RemoteProcess.WriteAt(valAddr, (byte)255);
                UnlockEquipment(stringAddr, resultAddr, valAddr);

                // has to be exactly 'collected' or the equipment gets dropped on the next load
                RemoteProcess.WriteAt(valAddr, CollectibleCollected);
                NoticeDeadSpartans(stringAddr, resultAddr, valAddr);
                    
            });

            void UnlockEquipment(nint stringAddr, nint resultAddr, nint valAddr)
            {
                foreach (var k in PersistenceKeys.EquipmentKeys)
                {
                    var keyAddr = this.allocator.WriteString(k);
                    RemoteProcess.WriteAt(stringAddr, keyAddr);
                    Engine.Persistence_TryCreateKeyFromString(0, resultAddr, stringAddr);
                    Engine.Persistence_SetBoolKey(0, resultAddr, valAddr);
                }
            }

            void NoticeDeadSpartans(nint stringAddr, nint resultAddr, nint valAddr)
            {
                foreach (var k in PersistenceKeys.SpartanKeys)
                {
                    var keyAddr = this.allocator.WriteString(k);
                    RemoteProcess.WriteAt(stringAddr, keyAddr);
                    Engine.Persistence_TryCreateKeyFromString(0, resultAddr, stringAddr);
                    Engine.Persistence_SetByteKey(0, resultAddr, valAddr);
                }
            }
        }

        public async Task ResetAllEquipment()
        {
            await Operation("Resetting Equipment Levels", () =>
            {
                var stringAddr = this.allocator.Allocate(8);
                var resultAddr = this.allocator.Allocate(8);

                var valAddr = this.allocator.Allocate(1);
                RemoteProcess.WriteAt(valAddr, (byte)0);

                foreach(var k in PersistenceKeys.EquipmentLevels)
                {
                    var keyAddr = this.allocator.WriteString(k);
                    RemoteProcess.WriteAt(stringAddr, keyAddr);
                    Engine.Persistence_TryCreateKeyFromString(0, resultAddr, stringAddr);
                    Engine.Persistence_SetByteKey(0, resultAddr, valAddr);
                }
            });
        }

        public async Task SetEquipmentPoints(int value)
        {
            await Operation($"Setting Equipment Points to {value}", () =>
            {
                var stringAddr = this.allocator.Allocate(8);
                var resultAddr = this.allocator.Allocate(8);
                var valAddr = this.allocator.Allocate(sizeof(int));
                RemoteProcess.WriteAt(valAddr, value);

                var keyAddr = this.allocator.WriteString("Equipment_Points");
                RemoteProcess.WriteAt(stringAddr, keyAddr);

                Engine.Persistence_TryCreateKeyFromString(0, resultAddr, stringAddr);
                Engine.Persistence_SetLongKey(0, resultAddr, valAddr);
            });
        }

        public async Task SpawnWeapon(TagInfo weapon)
        {
            // Our func takes these 'global' tag IDs, but will only succeed if they're
            // available in the 'tag translation table' (as I'm calling it)
            // Need to scan this table and build up a list of available weapons to create
            // Also need to figure out how variants really work :)
            // ObjectGetVariant[228] Object->StringId      00aa553c // 00aa54fc
            // object_set_variant[236] Object,StringId->Void   00f17524 // 00aa6f00

            var name = Path.GetFileNameWithoutExtension(weapon.Name);

            await Operation($"Weapon Requested: {name}", () =>
            {
                var player = Engine.player_get(0);
                var created = Engine.Object_PlaceTagAtObjectLocation(weapon.Id, player);

                if ((int)created == -1)
                    ShowMessage("failed to spawn weap");
                else
                    ShowMessage($"   spawned {name}");
            });
        }

        public async Task SpawnVehicle(TagInfo vehicle)
        {
            // Our func takes these 'global' tag IDs, but will only succeed if they're
            // available in the 'tag translation table' (as I'm calling it)
            // Need to scan this table and build up a list of available weapons to create
            // Also need to figure out how variants really work :)
            // ObjectGetVariant[228] Object->StringId      00aa553c // 00aa54fc
            // object_set_variant[236] Object,StringId->Void   00f17524 // 00aa6f00

            var name = Path.GetFileNameWithoutExtension(vehicle.Name);

            await Operation($"Vehicle Requested: {name}", () =>
            {
                var player = Engine.player_get(0);
                var created = Engine.Object_PlaceTagAtObjectLocation(vehicle.Id, player);

                if ((int)created == -1)
                    ShowMessage("failed to spawn vehi");
                else
                    ShowMessage($"   spawned {name}");
            });
        }

        public async Task SpawnBiped(TagInfo character)
        {
            // Our func takes these 'global' tag IDs, but will only succeed if they're
            // available in the 'tag translation table' (as I'm calling it)
            // Need to scan this table and build up a list of available weapons to create
            // Also need to figure out how variants really work :)
            // ObjectGetVariant[228] Object->StringId      00aa553c // 00aa54fc
            // object_set_variant[236] Object,StringId->Void   00f17524 // 00aa6f00

            var name = Path.GetFileNameWithoutExtension(character.Name);

            await Operation($"Biped Requested: {name}", () =>
            {
                var player = Engine.player_get(0);
                var created = Engine.Object_PlaceTagAtObjectLocation(character.Id, player);

                if ((int)created == -1)
                    ShowMessage("failed to spawn biped");
                else
                    ShowMessage($"   spawned {name}");
            });
        }

        internal async Task ToggleGameTimePause()
        {
            var pauseState = GameTimeIsPaused();
            await Operation(!pauseState ? "Freezing time" : "Thawing time", () =>
            {
                if (this.offsets.GameTimeGlobalsResolverImport != 0)
                {
                    // no Game_TimeSetPaused on current patch, zeroing the time multiplier does the same thing
                    var addr = GetGameTimeGlobalsAddress();
                    this.RemoteProcess.WriteAt<float>(addr + GameTimeGlobals.GameTimeMultiplierOffset, !pauseState ? 0f : 1f);
                }
                else
                {
                    Engine.Game_TimeSetPaused(!pauseState);
                }
            });
        }

        internal bool GameTimeIsPaused()
        {
            this.RemoteProcess.ReadAt<GameTimeGlobals>(GetGameTimeGlobalsAddress(), out var timeGlobals);

            if (this.offsets.GameTimeGlobalsResolverImport != 0)
                return timeGlobals.GameTimeMultiplier == 0;

            return timeGlobals.Suspended == 0x0040;
        }

        internal async Task ToggleAi()
        {
            var enable = AiDisabled();
            await Operation(enable ? "AI enabled" : "AI disabled", () =>
            {
                Engine.ai_enable(enable);
            });
        }

        internal bool AiDisabled()
        {
            return !Engine.ai_enabled();
        }

        internal async Task NukeAi()
        {
            await Operation("Dropping nuke", async () =>
            {
                await Task.Delay(500);
                Engine.ai_kill_all();
            });
        }

        internal async Task ToggleSkull(string name, int id)
        {
            await Operation($"Toggling skull {name}", async () =>
            {
                var engineId = id + (int)this.offsets.SkullIdOffset;
                var en = this.Engine.is_skull_active(engineId);
                SetSkullEnabled(engineId, !en);
                ShowMessage($"   [{(!en ? "ON" : "OFF")}]");
            });
        }

        internal bool GetSkullState(int id)
        {
            return Engine.is_skull_active(id + (int)this.offsets.SkullIdOffset);
        }

        // skull_enable is gone on current patch, so do what selecting a skull does instead
        private void SetSkullEnabled(int engineId, bool enable)
        {
            if (this.offsets.SkullOptionsWordOffset != 0)
            {
                var bit = (ushort)(1 << engineId);

                var optionsWord = this.Engine.GetGameStateFlagsBase() + this.offsets.SkullOptionsWordOffset;
                this.RemoteProcess.ReadAt<ushort>(optionsWord, out var opt);
                this.RemoteProcess.WriteAt<ushort>(optionsWord, enable ? (ushort)(opt | bit) : (ushort)(opt & ~bit));

                var runtimeWord = this.Engine.GetSkullStateBase() + this.offsets.SkullRuntimeWordOffset;
                this.RemoteProcess.ReadAt<ushort>(runtimeWord, out var rt);
                this.RemoteProcess.WriteAt<ushort>(runtimeWord, enable ? (ushort)(rt | bit) : (ushort)(rt & ~bit));

                this.Engine.ApplySkullState(runtimeWord);
                return;
            }

            this.Engine.skull_enable(engineId, enable);
        }

        public void ShowMessage(string message)
        {
            var playerIdThing = 0xEC700000;

            var stringAddress = this.allocator.WriteString(message, Encoding.Unicode);

            this.Utilities.ShowMessage(playerIdThing, stringAddress, 5f);
        }

        private readonly CancellationTokenSource watchCts = new();
        private Process? attachedProcess;

        public void Initialize()
        {
            logger.LogInformation("Setting up context");
            _ = Task.Run(() => WatchForGame(watchCts.Token));
        }

        // superintendent only looks at the first HaloInfinite process, which can be the EAC launcher
        // or multiplayer on steam, so pick out the campaign one ourselves
        private async Task WatchForGame(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (attachedProcess != null && attachedProcess.HasExited)
                    {
                        attachedProcess = null;
                        this.RemoteProcess.DetachFromProcess();
                        OnProcessDetached();
                    }

                    if (attachedProcess == null)
                    {
                        var candidate = HaloProcesses.FindAttachable();
                        if (candidate != null && AttachGuard(candidate.Process))
                        {
                            logger.LogInformation("Attaching to {kind} process {pid} at {path}", candidate.Kind, candidate.Process.Id, candidate.ImagePath);
                            this.RemoteProcess = new RpcRemoteProcess(candidate.Process.Id);
                            attachedProcess = candidate.Process;
                            OnProcessAttached(candidate.Process.Id);
                        }
                    }
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 0x5/*ACCESS_DENIED*/)
                {
                    App.RestartAsAdmin();
                    return;
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Process attach failed");
                }

                try { await Task.Delay(1000, token); }
                catch (OperationCanceledException) { return; }
            }
        }

        private bool AttachGuard(Process process)
        {
            if ((DateTime.Now - process.StartTime).TotalSeconds < 15)
                return false;

            var version = GetGameVersion(process);
            var tmpOffsets = this.offsetProvider.GetOffsets(version);

            if (tmpOffsets == InfiniteOffsets.Unknown)
            {
                //MessageBox.Show($"Game Version {version} is not yet supported by this tool");
                return false; 
            }

            var found = TryGetMainThread(process, tmpOffsets, out var tid);

            if (process.HasExited) return false;
            return found;
        }

        private void OnProcessAttached(int processId)
        {
            if (ProcessId == processId)
            {
                logger.LogWarning("Redundant process attach callback fired for pid {PID}", processId);
                return;
            }

            var proc = this.RemoteProcess.Process;

            logger.LogInformation("Attaching to {exe}, version: {version}", proc?.MainModule?.FileName, proc?.MainModule?.FileVersionInfo.ToString());

            this.ProcessId = processId;
            this.Bootstrap();
            this.OnAttach?.Invoke(this, new EventArgs());
        }

        private void OnProcessDetached()
        {
            this.BeforeDetach?.Invoke(this, new EventArgs());
            logger.LogInformation("Detaching from process {PID}", this.ProcessId);
            this.ProcessId = 0;
            this.RevertFlagOffset = 0;
            this.CheckpointFlagAddress = 0;
        }

        public void Bootstrap()
        {
            logger.LogInformation("Bootstrapping for new process {PID}", this.ProcessId);
            if (this.RemoteProcess.Process == null) throw new Exception("Remote process was not available");

            try
            {
                this.offsets = LoadOffsets();
                this.Engine = offsets.CreateClient(this.RemoteProcess);

                Retry(() => GetMainThreadInfo(this.RemoteProcess.Process, offsets), times: 30, delay: 3000);

                SetupWorkspace();

                Utilities = Codegen.Generate(this.offsets, this.RemoteProcess);
            }
            catch { }
        }

        private void SetupWorkspace()
        {
            if (this.allocator != null)
            {
                try
                {
                    lock (this.allocator)
                    {
                        this.allocator.Dispose();
                    }
                }
                catch { }
            }

            this.allocator = new ArenaAllocator(this.RemoteProcess, 4 * 1024 * 1024); // 4MB working area
        }

        public string GetGameVersion(Process? p = null)
        {
            var proc = p ?? this.RemoteProcess.Process;
            // TODO: winstore version on the exe is not available, need to find a reliable source of version info to not have latest version hardcoded for winstore fallback
            
            // IDEA: find location of version strings for each version, iterate over known and read, check version string equality
            
            return proc?.MainModule?.FileVersionInfo.FileVersion ?? LatestVersion;
        }

        public InfiniteOffsets LoadOffsets()
        {
            this.offsets = this.offsetProvider.GetOffsets(GetGameVersion(this.RemoteProcess.Process));
            return this.offsets;
        }


        private const string mainThreadDescription = "00 MAIN";
        private unsafe bool TryGetMainThread(Process process, InfiniteOffsets offsets, out uint threadId)
        {
            threadId = default;
            var remote = new PinvokeRemoteProcess(process.Id);

            uint? mainThreadId = null;

            
            var threadTable = new GameThreadTableEntry[58];
            remote.ReadPointerSpan(offsets.ThreadTable, threadTable);

            foreach (var entry in threadTable)
            {
                var end = entry.Name;
                while (*end != 00 && (end - entry.Name) < 32) end++;
                var name = Encoding.UTF8.GetString(entry.Name, (int)(end - entry.Name));

                if (name == mainThreadDescription)
                {
                    threadId = entry.ThreadId;
                    this.logger.LogInformation("Main thread found from table: {tid}", mainThreadId);
                    return true;
                }
            }
            

            threadId = default;
            return false;
        }

        private unsafe bool GetMainThreadInfo(Process process, InfiniteOffsets offsets)
        {
            IntPtr handle = Win32.OpenProcess(AccessPermissions.ProcessQueryInformation | AccessPermissions.ProcessVmRead, false, process.Id);
            if (handle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if (TryGetMainThread(process, offsets, out var mainThreadId))
            {
                this.logger.LogInformation("Main thread found, finding TEB");

                var thandle = Win32.OpenThread(ThreadAccess.QUERY_INFORMATION, false, mainThreadId);
                if (thandle == IntPtr.Zero)
                {
                    logger.LogError(new Win32Exception(Marshal.GetLastWin32Error()), "Error during thread scanning");
                }

                var tinfo = new ThreadBasicInformation();
                var hr = Win32.NtQueryInformationThread(thandle, ThreadInformationClass.ThreadBasicInformation, ref tinfo, Marshal.SizeOf(tinfo), out var tinfoReq);
                if (hr != 0)
                {
                    Win32.CloseHandle(handle);
                    Win32.CloseHandle(thandle);
                    logger.LogError(new Win32Exception(Marshal.GetLastWin32Error()), "Error during NtQueryInformationThread, ThreadBasicInformation query {hr}, req {tinfoReq}", hr, tinfoReq);
                    return false;
                }

                if (tinfo.TebBaseAddress == IntPtr.Zero)
                {
                    Win32.CloseHandle(handle);
                    Win32.CloseHandle(thandle);
                    logger.LogWarning($"TEB base address from discovered thread was zero, TID:{mainThreadId,5:x}");
                    return false;
                }

                logger.LogInformation($"Reading TEB for TID: {mainThreadId,5:x}, teb: {tinfo.TebBaseAddress}");

                TEB teb = default;
                this.RemoteProcess.ReadAt(tinfo.TebBaseAddress, out teb);

                mainThread = (thandle, tinfo, teb);

                logger.LogInformation($"TID: {mainThreadId,5:x}, TEB: {tinfo.TebBaseAddress:x16}, TLS Expansion: {teb.TlsExpansionSlots:x16}");


                Win32.CloseHandle(handle); 
                Win32.CloseHandle(thandle);

                return true;
            }

            Win32.CloseHandle(handle);
            return false;
        }

        object prepLock = new();
        nint[] previousTlsValues = Array.Empty<nint>();
        public void PrepareForScriptCalls()
        {
            lock(prepLock)
            {
                SetupStaticTls();
                SyncTlsSlots();
            }
        }

        private void SetupStaticTls()
        {
            // Update checked values in static thread local storage
            var tlp = this.RemoteProcess.GetThreadLocalPointer();
            var magic = this.Engine.ReadThreadLocalStaticInitializer();

            this.RemoteProcess.ReadAt(tlp, out nint tlMem);
            var staticTlsSlot = this.offsets.StaticTlsSlotOffset != 0 ? this.offsets.StaticTlsSlotOffset : 32;

            if (this.offsets.StaticTlsThreadFlagOffset != 0)
            {
                // current patch: the epoch is only 4 bytes, other per-thread state sits right after it
                this.RemoteProcess.WriteAt<int>(tlMem + staticTlsSlot, (int)magic);

                // engine thread flag, physics/lock code checks it
                this.RemoteProcess.WriteAt<byte>(tlMem + this.offsets.StaticTlsThreadFlagOffset, 1);
            }
            else
            {
                this.RemoteProcess.WriteAt(tlMem + staticTlsSlot, magic);
                this.RemoteProcess.WriteAt<byte>(tlMem + 320, 1);
                this.RemoteProcess.WriteAt<byte>(tlMem + 325, 0);
            }
        }

        private unsafe void SyncTlsSlots()
        {
            const int start = 16; // skip first X values, might need to adjust
            const int normalSlotCount = 64;
            const int expansionSlotStart = normalSlotCount;
            const int expansionSlotCount = 1024;
            const int totalCount = normalSlotCount + expansionSlotCount;

            Span<nint> newVals = stackalloc nint[totalCount];

            // Grab lower 64 (reading new TEB here instead of using mainThread.teb since
            // it could have gotten out of date since it was first read)
            this.RemoteProcess.ReadAt<TEB>(mainThread.tinfo.TebBaseAddress, out var teb);
            for (var i = 0; i < 64; i++)
            {
                newVals[i] = (nint)teb.TlsSlots[i];
            }

            // Grab expansion slots
            var byteDest = MemoryMarshal.Cast<nint, byte>(newVals.Slice(expansionSlotStart));
            this.RemoteProcess.ReadSpanAt(mainThread.teb.TlsExpansionSlots, byteDest);

            // Don't write if we don't need to
            if (newVals.SequenceEqual(previousTlsValues))
                return;

            for (var i = start; i < totalCount; i++)
            {
                var newVal = newVals[i];

                if(previousTlsValues.Length == 0 || newVal != previousTlsValues[i])
                {
                    this.RemoteProcess.SetTlsValue(i, newVal);
                }
            }

            previousTlsValues = newVals.ToArray();
        }


        private void Retry(Func<bool> action, int times = 5, int delay = 1000)
        {
            while(times > 0)
            {
                times--;

                try
                {
                    if (action())
                    {
                        return;
                    }
                    else
                    {
                        this.logger.LogWarning("Action did not complete");
                    }
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Failure during action");

                    if(times <= 0)
                    {
                        throw;
                    }
                }

                this.logger.LogInformation("Retry {times}", times);

                Thread.Sleep(delay);
            }

            throw new Exception("Action did not complete successfully");
        }

        private bool disposedValue = false;
        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    this.watchCts.Cancel();
                    this.allocator?.Dispose();
                    this.RemoteProcess.EjectMombasa();
                    this.RemoteProcess?.Dispose();
                }

                // TODO: set large fields to null
                disposedValue = true;
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
        }

        private async Task Operation(string message, Action func, string? log = null)
        {
            using var l = await StartExclusiveOperation();

            log ??= message;
            this.logger.LogInformation($"UserOperation: {log}");
            this.PrepareForScriptCalls();
            var success = false;

            try
            {
                this.ShowMessage(message);
                func();
                success = true;
            }
            catch(Exception e)
            {
                try
                {
                    this.ShowMessage($"Failure during {message}, check logs");
                }
                catch { }

                this.logger.LogError(e, $"Failure during {message}");
            }
            finally
            {                
                this.allocator.Reclaim(zero: true);
            }
        }

        private async Task Operation(string message, Func<Task> func, string? log = null)
        {
            log ??= message;
            this.logger.LogInformation($"UserOperation: {log}");
            this.PrepareForScriptCalls();
            var success = false;

            try
            {
                this.ShowMessage(message);
                await func();
                success = true;
            }
            catch (Exception e)
            {
                try
                {
                    this.ShowMessage($"Failure during {message}, check logs");
                }
                catch { }

                this.logger.LogError(e, $"Failure during {message}");
            }
            finally
            {
                this.allocator.Reclaim(zero: true);
            }
        }

        internal async Task ForceSkipCutscene()
        {
            // small delay to avoid skipping too close to the start of the cutscene
            await Task.Delay(60);
            await Operation("Skipping CS", () => this.Engine.composer_debug_cinematic_skip(), "Skip cutscene requested");
        }

        private const int CampfireTypeStandard = 0;
        private const int CampfireTypeGoldenPath = 1;

        internal async Task ResetOrLaunchMap(uint? loadedMapId, uint? loadedSpawnId, bool loadedStoryComplete = false, bool restartMission = true)
        {
            if (!loadedMapId.HasValue || loadedMapId.Value <= 0)
                return;

            if (this.offsets.ResolveGameStateStuff == null)
            {
                this.logger.LogWarning("Map relaunch skipped: ResolveGameStateStuff is not mapped for this build");
                return;
            }

            var state = Engine.ResolveGameStateStuff();
            var mapIdOffset = this.offsets.CurrentMapIdOffset != 0 ? this.offsets.CurrentMapIdOffset : 0xe887c;
            this.RemoteProcess.ReadAt<uint>(state + mapIdOffset, out var curr);

            if (curr == loadedMapId || this.offsets.RestartMission == null)
            {
                Engine.map_reset();
                return;
            }

            if (this.offsets.Campfire_StartLevelFromType == null || this.offsets.Engine_GetCurrentTime == null)
            {
                if (restartMission)
                    Engine.RestartMission();
                return;
            }

            if (loadedStoryComplete)
            {
                // nothing left to restart, so just go to the open world campfire
                Engine.Campfire_StartLevelFromType(CampfireTypeStandard);
                return;
            }

            // current patch only picks up the loaded mission after a reload, so reload first and restart after
            var before = (long)Engine.Engine_GetCurrentTime();
            Engine.Campfire_StartLevelFromType(CampfireTypeGoldenPath);

            if (!restartMission)
                return;

            if (!await WaitForLevelReload(before, TimeSpan.FromSeconds(90)))
            {
                this.logger.LogWarning("Map relaunch: the level didn't reload in time; RestartMission skipped");
                return;
            }

            // give the mission scripts a sec to pick the mission
            await Task.Delay(TimeSpan.FromSeconds(3));

            using (await StartExclusiveOperation())
            {
                this.PrepareForScriptCalls();
                Engine.RestartMission();
            }
        }

        // current time drops on a reload, then starts ticking again
        private async Task<bool> WaitForLevelReload(long before, TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            var sawReset = false;
            long last = -1;

            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(250);

                long now;
                using (await StartExclusiveOperation())
                {
                    this.PrepareForScriptCalls();
                    now = (long)Engine.Engine_GetCurrentTime();
                }

                if (!sawReset)
                {
                    sawReset = now == 0 || now < before;
                }
                else if (now > 0 && last > 0 && now > last)
                {
                    return true;
                }

                last = now;
            }

            return false;
        }

        internal async Task TogglePlayerNoClip()
        {
            var val = PlayerNoClip();
            await Operation($"Noclip [{(!val ? "ON" : "OFF")}]", () =>
            {
                var player = Engine.player_get(0);
                SetObjectPhysics(player, val);
            });
        }

        internal bool PlayerNoClip()
        {
            var player = (int)Engine.player_get(0);
            if (player == -1)
                return false;

            var objAddr = Engine.ResolveObjectPointer(player);

            if (objAddr == 0)
                return false;

            this.RemoteProcess.ReadAt<nint>(objAddr + 0xf0, out var flags);
            return (flags & 0x100) != 0;
        }

        // current patch inlines the game time accessor, so resolve it the same way the engine does
        private nint GetGameTimeGlobalsAddress()
        {
            if (this.offsets.GameTimeGlobalsResolverImport != 0)
            {
                return ResolveObfuscatedSubsystem(
                    this.offsets.GameTimeGlobalsResolverImport,
                    this.offsets.GameTimeGlobalsIndex,
                    (ulong)this.offsets.GameTimeGlobalsDecodeKey);
            }

            return Engine.GetGameTimeGlobalsAddress();
        }

        // resolver returns an obfuscated pointer, decoded as ROTR(ptr, 16) ^ key (key is per build)
        private nint ResolveObfuscatedSubsystem(nint resolverImportRva, nint indexGlobalRva, ulong decodeKey)
        {
            var baseOffset = this.RemoteProcess.GetBaseOffset();
            this.RemoteProcess.ReadAt<nint>(baseOffset + resolverImportRva, out var resolverFn);
            this.RemoteProcess.ReadAt<int>(baseOffset + indexGlobalRva, out var index);

            var result = this.RemoteProcess.CallFunctionAt<nint>(resolverFn, (nint)index,
                null, null, null, null, null, null, null, null, null, null);
            ulong encoded = (ulong)(long)result.Item2;
            if (encoded == 0)
                return 0;

            ulong decoded = ((encoded >> 16) | (encoded << 48)) ^ decodeKey;
            return (nint)decoded;
        }

        internal async Task ToggleSlowMo()
        {
            var val = SlowMoActivated();
            await Operation($"SlowMo [{(!val ? "ON" : "OFF")}]", () =>
            {
                var addr = GetGameTimeGlobalsAddress();
                this.RemoteProcess.WriteAt<float>(addr + GameTimeGlobals.TickRateReciprocalOffset, val ? 1f/60f : 1f / 120f);
            });
        }

        internal bool SlowMoActivated()
        {
            this.RemoteProcess.ReadAt<GameTimeGlobals>(GetGameTimeGlobalsAddress(), out var timeGlobals);
            return timeGlobals.TickRateReciprocal < 0.016f;
        }

        internal async Task ToggleFastMo()
        {
            var val = FastMoActivated();
            await Operation($"FastMo [{(!val ? "ON" : "OFF")}]", () =>
            {
                var addr = GetGameTimeGlobalsAddress();
                this.RemoteProcess.WriteAt<float>(addr + GameTimeGlobals.GameTimeMultiplierOffset, val ? 1 : 3);
            });
        }

        internal bool FastMoActivated()
        {
            this.RemoteProcess.ReadAt<GameTimeGlobals>(GetGameTimeGlobalsAddress(), out var timeGlobals);
            return timeGlobals.GameTimeMultiplier > 1;
        }

        internal async Task ToggleCoords()
        {
            var val = CoordsOn();
            await Operation($"Pancam [{(!val ? "ON" : "OFF")}]", () =>
            {
                var start = this.Engine.GetGameStateFlagsBase();
                this.RemoteProcess.WriteAt<byte>(start + this.offsets.CheatsEnabledOffset, 1);

                var flags = this.Engine.ResolveCheatFlagsLocation();
                this.RemoteProcess.WriteAt<byte>(flags + this.offsets.PancamEnabledOffset, val ? (byte)0 : (byte)1);
            });
        }

        internal bool CoordsOn()
        {
            if(!this.Engine.CheatsAreEnabled())
                return false;

            var flags = this.Engine.ResolveCheatFlagsLocation();
            if (flags == 0)
                return false;

            this.RemoteProcess.ReadAt<byte>(flags + this.offsets.PancamEnabledOffset, out var val);
            return val != 0;
        }

        internal void ChangeDifficulty(string v)
        {
            _ = Operation($"Diff -> {v}", async () =>
            {
                var diff = v switch
                {
                    "easy" => 0,
                    "normal" => 1,
                    "heroic" => 2,
                    "legendary" => 3,
                    _ => throw new NotImplementedException()
                };

                // game difficulty change will not take effect unless the game is loading, so revert first
                this.Engine.map_reset();
                await Task.Delay(300);
                this.Engine.game_difficulty(diff);
            });
        }

        internal async Task ToggleFlyCam()
        {
            var val = FlycamEnabled();
            await Operation($"Flycam [{(!val ? "ON" : "OFF")}]", () =>
            {
                var start = this.Engine.GetGameStateFlagsBase();
                this.RemoteProcess.WriteAt<byte>(start + this.offsets.CheatsEnabledOffset, 1);

                var flags = this.Engine.ResolveCheatFlagsLocation();
                this.RemoteProcess.WriteAt<byte>(flags + this.offsets.FlycamEnabledOffset, val ? (byte)0 : (byte)1);
            });
        }

        internal bool FlycamEnabled()
        {
            return this.Engine.FlycamIsEnabled();
        }


        SemaphoreSlim operationSemaphore = new SemaphoreSlim(1, 1);
        internal async Task<IDisposable> StartExclusiveOperation()
        {
            await operationSemaphore.WaitAsync();

            return new OperationScope(operationSemaphore);
        }

        private class OperationScope : IDisposable
        {
            private SemaphoreSlim operationSemaphore;

            public OperationScope(SemaphoreSlim operationSemaphore)
            {
                this.operationSemaphore = operationSemaphore;
            }

            public void Dispose()
            {
                operationSemaphore.Release();
            }
        }
    }
}
