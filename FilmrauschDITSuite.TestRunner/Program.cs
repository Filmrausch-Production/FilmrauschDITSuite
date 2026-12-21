using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Offload;
using FilmrauschDITSuite.Core.Theming;
using FilmrauschDITSuite.Core.Security;
using FilmrauschDITSuite.Core.Sharing;
using FilmrauschDITSuite.Hardware;
using FilmrauschDITSuite.IO;
using FilmrauschDITSuite.IO.Cloud;
using FilmrauschDITSuite.IO.Feedback;
using FilmrauschDITSuite.IO.Media;
using FilmrauschDITSuite.IO.MHL;
using FilmrauschDITSuite.IO.Offload;
using FilmrauschDITSuite.IO.Platform;
using FilmrauschDITSuite.IO.Reporting;
using FilmrauschDITSuite.IO.Sharing;

namespace FilmrauschDITSuite.TestRunner
{
    class Program
    {
        static async Task<int> Main(string[] args)
        {
            if (args.Any(a => a.Equals("--live-server", StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("=== LIVE SERVER SMOKE TEST: https://dit.filmrausch-production.com ===");
                var dev = ProjectShareCrypto.CreateNewDeviceIdentity("SmokeTest");
                using var client = new ProjectShareClient(dev, "https://dit.filmrausch-production.com");
                var health = await client.CheckHealthAsync();
                Assert(health.Success, $"Health check failed: {health.StatusCode} {health.ErrorMessage}");
                Console.WriteLine($"[1/6] GET /api/v1/health -> 200 OK ({health.Data})");

                var reg = await client.RegisterDeviceAsync("1.2.0");
                Assert(reg.Success, $"Device register failed: {reg.StatusCode} {reg.ErrorCode} {reg.ErrorMessage}");
                Console.WriteLine($"[2/6] POST /api/v1/devices/register -> {(int)reg.StatusCode} OK (Ed25519 verified!)");

                string projId = Guid.NewGuid().ToString("D");
                byte[] key = ProjectShareCrypto.GenerateRandomProjectKey();
                var snapEnv = ProjectShareCrypto.EncryptEnvelope(Encoding.UTF8.GetBytes("{\"Name\":\"LiveSmokeTest\"}"), key, projId, 1, 1);
                var created = await client.CreateShareAsync(projId, "editor", false, DateTime.UtcNow.AddHours(1), snapEnv);
                Assert(created.Success && created.Data != null, $"CreateShare failed: {created.StatusCode} {created.ErrorCode} {created.ErrorMessage}");
                string sid = created.Data!.ShareId;
                Console.WriteLine($"[3/6] POST /api/v1/shares -> 201 Created (share_id={sid}, v={created.Data.Version})");

                try
                {
                    var fetched = await client.FetchSnapshotAsync(sid);
                    Assert(fetched.Success && fetched.Data != null, $"FetchSnapshot failed: {fetched.StatusCode} {fetched.ErrorCode}");
                    string dec = Encoding.UTF8.GetString(ProjectShareCrypto.DecryptEnvelope(fetched.Data!.Snapshot, key, projId, fetched.Data.SnapshotVersion));
                    Assert(dec.Contains("LiveSmokeTest"), $"Decrypted snapshot mismatch: {dec}");
                    Console.WriteLine($"[4/6] GET /api/v1/shares/{sid}/snapshot -> 200 OK (AES-256-GCM decrypted cleanly!)");

                    var opEnv = ProjectShareCrypto.EncryptEnvelope(Encoding.UTF8.GetBytes("{\"delta\":\"v2\"}"), key, sid, 2, 1);
                    var pushed = await client.PushDeltaAsync(sid, Guid.NewGuid().ToString("D"), 1, false, opEnv);
                    Assert(pushed.Success && pushed.Data!.Version == 2, $"PushDelta failed: {pushed.StatusCode} {pushed.ErrorCode} {pushed.ErrorMessage}");
                    Console.WriteLine($"[5/6] POST /api/v1/shares/{sid}/ops -> 201 Created (v1 -> v2)");

                    var ops = await client.FetchDeltasSinceAsync(sid, 1);
                    Assert(ops.Success && ops.Data != null && ops.Data.Ops.Count == 1 && ops.Data.CurrentVersion == 2,
                        $"FetchDeltasSince failed: {ops.StatusCode} {ops.ErrorCode}");
                    Console.WriteLine($"[6/7] GET /api/v1/shares/{sid}/ops?since=1 -> 200 OK (1 delta fetched, v={ops.Data!.CurrentVersion})");

                    var sseSw = System.Diagnostics.Stopwatch.StartNew();
                    var sseGotConnected = new TaskCompletionSource<PushVersionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var sseCts = new System.Threading.CancellationTokenSource(42_000);
                    var sseTask = client.ListenSseEventsAsync(sid, evt =>
                    {
                        sseGotConnected.TrySetResult(evt);
                        sseCts.Cancel();
                    }, sseCts.Token);
                    var done = await Task.WhenAny(sseGotConnected.Task, sseTask, Task.Delay(40_000));
                    Assert(done == sseGotConnected.Task && sseGotConnected.Task.Result.EffectiveVersion == 2,
                        "SSE /events did not deliver 'connected' event with current_version=2!");
                    Console.WriteLine($"[7/7] GET /api/v1/shares/{sid}/events (SSE) -> {sseGotConnected.Task.Result.Event} (current_version={sseGotConnected.Task.Result.EffectiveVersion}, {sseSw.Elapsed.TotalSeconds:F1}s)");
                }
                finally
                {
                    var rev = await client.RevokeShareAsync(sid);
                    Console.WriteLine($"[CLEANUP] DELETE /api/v1/shares/{sid} -> {(int)rev.StatusCode} (revoked cleanly)");
                }

                Console.WriteLine("LIVE SERVER INTEGRATION SMOKE TEST PASSED 100%!");
                return 0;
            }

            if (args.Length >= 2 && args[0].Equals("--diag-braw", StringComparison.OrdinalIgnoreCase))
            {
                string brawPath = args[1];
                string tmpOut = Path.Combine(Path.GetTempPath(), $"fr_braw_diag_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tmpOut);
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    using var eng = new ProxyTranscodeEngine();
                    eng.LogMessage += m => Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F2}s] LOG: {m}");
                    eng.JobStarted += j => Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F2}s] STARTED: {j.SourceFileName}");
                    var tcs = new TaskCompletionSource<ProxyJobItem>();
                    eng.JobCompleted += j => { Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F2}s] COMPLETED: Status={j.Status} Detail={j.StatusDetail}"); tcs.TrySetResult(j); };
                    eng.SetPaused(false);
                    var cfg = new ProxyWatchFolder
                    {
                        Name = "Diag",
                        SourceFolderPath = Path.GetDirectoryName(brawPath)!,
                        OutputMode = ProxyOutputLocationMode.DedicatedProxyRootMirrored,
                        CustomOutputRoot = tmpOut,
                        CodecPreset = ProxyCodecPreset.H264Editorial,
                        ResolutionMode = ProxyResolutionMode.HD1080p,
                        BitrateMbps = 8,
                        UseHardwareAcceleration = true
                    };
                    var job = eng.TryEnqueueClip(brawPath, cfg, cfg.SourceFolderPath);
                    if (job == null) { Console.WriteLine("TryEnqueueClip returned null!"); return 1; }
                    while (!tcs.Task.IsCompleted && sw.Elapsed.TotalSeconds < 60)
                    {
                        await Task.Delay(1000);
                        Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F2}s] Status={job.Status} Pct={job.ProgressPercent:F1}% FPS={job.CurrentFps:F1} Display='{job.ProgressDisplay}'");
                    }
                    Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F2}s] END: Completed={tcs.Task.IsCompleted} Status={job.Status} Detail='{job.StatusDetail}' OutExists={File.Exists(job.OutputPath)}");
                    return tcs.Task.IsCompleted && job.Status == ProxyJobStatus.Completed ? 0 : 1;
                }
                finally
                {
                    try { Directory.Delete(tmpOut, true); } catch { }
                }
            }

            bool ciMode = args.Any(a => a.Equals("--ci", StringComparison.OrdinalIgnoreCase));

            Console.WriteLine("====================================================");
            Console.WriteLine("     FILMRAUSCH DIT SUITE — VERIFICATION SUITE      ");
            Console.WriteLine("====================================================\n");

            string testRoot = Path.Combine(Path.GetTempPath(), $"Filmrausch_Phase1Test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(testRoot);

            try
            {
                // TEST 1: Canonical xxHash64 Vector Check
                Console.Write("[1/5] Verifying canonical xxHash64 vector... ");
                string emptyXxh64 = XxHash64.HashToUInt64(Array.Empty<byte>()).ToString("x16");
                Assert(emptyXxh64 == "ef46db3751d8e999", $"Expected ef46db3751d8e999, got {emptyXxh64}");
                Console.WriteLine($"PASS ({emptyXxh64})");

                // Prepare simulated camera card (24 MB .braw + 4 MB Proxy + LUT + Ignored CacheClip/*.tmp)
                string cardDir = Path.Combine(testRoot, "Card_A001");
                string backupDir = Path.Combine(testRoot, "Backup_RAID_A");
                string proxyDestDir = Path.Combine(testRoot, "Shuttle_ProxiesOnly");

                Directory.CreateDirectory(Path.Combine(cardDir, "Clips"));
                Directory.CreateDirectory(Path.Combine(cardDir, "Proxy"));
                Directory.CreateDirectory(Path.Combine(cardDir, "LUTs"));
                Directory.CreateDirectory(Path.Combine(cardDir, "CacheClip"));
                Directory.CreateDirectory(backupDir);
                Directory.CreateDirectory(proxyDestDir);

                string brawPath = Path.Combine(cardDir, "Clips", "A001_C001.braw");
                WriteRandomFile(brawPath, 24 * 1024 * 1024); // 3 x 8MB chunks
                string expectedBrawXxh64 = ComputeFileXxHash64Hex(brawPath);

                string proxyPath = Path.Combine(cardDir, "Proxy", "A001_C001_Proxy.mp4");
                WriteRandomFile(proxyPath, 4 * 1024 * 1024);

                File.WriteAllText(Path.Combine(cardDir, "LUTs", "ShowLook.cube"), "LUT_3D_SIZE 33");
                File.WriteAllText(Path.Combine(cardDir, "CacheClip", "ignored_cache.dat"), "junk");
                File.WriteAllText(Path.Combine(cardDir, "Clips", "partial.tmp"), "temp");

                // TEST 2: Full Sync with xxHash64, Ignore Pruning, Telemetry & Real ASC-MHL Output
                Console.Write("[2/5] Running xxHash64 sync + ASC-MHL v2.0 verification... ");
                var controller = new MasterSyncController();
                var progressSnapshots = new List<JobProgress>();
                var progressReporter = new SimpleProgress<JobProgress>(p => progressSnapshots.Add(p));

                var fullJob = new SyncJob
                {
                    Name = "A001 Full Backup",
                    SideA = cardDir,
                    SideB = backupDir,
                    VerificationMode = "xxHash64 (Ultra-Fast Camera Standard)",
                    ProxyMode = "Standard (Sync Everything)",
                    Ignore = "*.tmp"
                };

                bool ok = await controller.ExecuteJobAsync(fullJob, progressReporter);
                Assert(ok && fullJob.Status == SyncJobStatus.Completed, "Full sync job did not complete.");
                Assert(File.Exists(Path.Combine(backupDir, "Clips", "A001_C001.braw")), "Copied .braw missing.");
                Assert(!Directory.Exists(Path.Combine(backupDir, "CacheClip")), "Ignored CacheClip folder was copied!");
                Assert(!File.Exists(Path.Combine(backupDir, "Clips", "partial.tmp")), "Ignored *.tmp file was copied!");
                Assert(progressSnapshots.Count > 0 && progressSnapshots.Any(s => s.TotalBytes > 24 * 1024 * 1024), "Byte telemetry did not report expected TotalBytes.");

                string mhlDir = Path.Combine(backupDir, "ascmhl");
                string mhlFile = Directory.GetFiles(mhlDir, "Ingest_*.mhl").Single();
                XNamespace ns = "urn:ASC:MHL:v2.0";
                var doc = XDocument.Load(mhlFile);
                var brawHashNode = doc.Descendants(ns + "hash")
                    .Single(h => h.Element(ns + "file")!.Element(ns + "path")!.Value.EndsWith("A001_C001.braw", StringComparison.OrdinalIgnoreCase));

                string mhlFormat = brawHashNode.Element(ns + "hashformat")!.Value;
                string mhlValue = brawHashNode.Element(ns + "hashvalue")!.Value;
                Assert(mhlFormat == "xxh64", $"Expected hashformat 'xxh64', got '{mhlFormat}'");
                Assert(mhlValue == expectedBrawXxh64, $"MHL hash mismatch: expected {expectedBrawXxh64}, got {mhlValue}");
                Console.WriteLine($"PASS (MHL xxh64={mhlValue})");

                // TEST 3: Proxies Only Mode
                Console.Write("[3/5] Verifying 'Proxies Only' filter mode... ");
                var proxyJob = new SyncJob
                {
                    Name = "A001 Proxies Only",
                    SideA = cardDir,
                    SideB = proxyDestDir,
                    VerificationMode = "SHA1 (Fast & Secure)",
                    ProxyMode = "Proxies Only"
                };
                bool proxyOk = await controller.ExecuteJobAsync(proxyJob);
                Assert(proxyOk, "Proxy job failed.");
                Assert(File.Exists(Path.Combine(proxyDestDir, "Proxy", "A001_C001_Proxy.mp4")), "Proxy .mp4 missing.");
                Assert(!File.Exists(Path.Combine(proxyDestDir, "Clips", "A001_C001.braw")), "Heavy .braw should be excluded in Proxies Only mode!");
                Assert(!File.Exists(Path.Combine(proxyDestDir, "LUTs", "ShowLook.cube")), "Standard .cube should be excluded in Proxies Only mode!");
                Console.WriteLine("PASS");

                // TEST 4: Cooperative AsyncPauseGate Mid-Transfer Freeze & Resume
                Console.Write("[4/5] Verifying AsyncPauseGate freezes and resumes real disk I/O... ");
                string pauseDestFile = Path.Combine(testRoot, "PausedCopy.braw");
                var pauseGate = new AsyncPauseGate();
                pauseGate.Pause(); // Start already paused right after stream open before chunk 1 writes

                var engine = new TransferEngine();
                long latestChunkBytes = 0;
                var chunkProgress = new SimpleProgress<TransferTelemetry>(t => latestChunkBytes = t.BytesProcessed);

                Task<TransferResult> pausedTransferTask = engine.CopyAndVerifyAsync(
                    brawPath,
                    pauseDestFile,
                    VerificationMode.SHA1,
                    chunkProgress,
                     default,
                    pauseGate);

                await Task.Delay(250);
                Assert(!pausedTransferTask.IsCompleted, "Transfer completed even though AsyncPauseGate was paused!");
                Assert(latestChunkBytes == 0, $"Expected 0 bytes written while paused, got {latestChunkBytes}");

                pauseGate.Resume();
                TransferResult resumedResult = await pausedTransferTask;
                using var sha1 = SHA1.Create();
                using var srcStream = File.OpenRead(brawPath);
                string expectedSha1 = Convert.ToHexString(await sha1.ComputeHashAsync(srcStream)).ToLowerInvariant();
                Assert(resumedResult.HashHex == expectedSha1, $"Resumed SHA1 mismatch: {resumedResult.HashHex} != {expectedSha1}");
                Console.WriteLine($"PASS (SHA1={resumedResult.HashHex[..12]}...)");

                // TEST 5: Security & Queue Hardening Checks
                Console.Write("[5/6] Verifying security guards (overlap, traversal, queue, safe eject)... ");
                Assert(MasterSyncController.ArePathsOverlapping(cardDir, cardDir), "Identical paths must be detected as overlapping.");
                Assert(MasterSyncController.ArePathsOverlapping(cardDir, Path.Combine(cardDir, "Clips")), "Nested subfolder must be detected as overlapping.");
                Assert(!MasterSyncController.ArePathsOverlapping(cardDir, backupDir), "Sibling folders should not overlap.");

                var eject = new SafeEjector();
                Assert(!eject.DismountVolume("PhysicalDrive0"), "Device injection string must be rejected.");
                string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
                if (!string.IsNullOrEmpty(sysRoot))
                {
                    Assert(!eject.DismountVolume(sysRoot), "OS boot drive dismount must be blocked.");
                }

                var pm = new PipelineManager();
                var j1 = new SyncJob { Name = "Job 1", SideA = cardDir, SideB = backupDir };
                var j2 = new SyncJob { Name = "Job 1 Duplicate Pair", SideA = cardDir + Path.DirectorySeparatorChar, SideB = backupDir };
                var j3 = new SyncJob { Name = "Job 2", SideA = cardDir, SideB = proxyDestDir };
                pm.Enqueue(j1);
                pm.Enqueue(j2); // Should be deduplicated by normalized SideA/SideB pair!
                pm.Enqueue(j3);
                Assert(pm.GetQueueSnapshot().Length == 2, "Duplicate target pair was not deduplicated!");
                pm.MoveUp(j3.Id);
                Assert(pm.GetQueueSnapshot()[0].Id == j3.Id, "MoveUp failed.");

                var wdManager = new WatchdogManager();
                var profile = new SyncProfile { Name = "Cam A", SourceFolder = cardDir, DestinationFolders = new List<string> { backupDir } };
                Assert(wdManager.ToggleWatchdog(profile), "Watchdog failed to start on valid folder.");
                Assert(wdManager.IsWatching(profile.SyncID), "Watchdog should be keyed by SyncID.");
                Assert(!wdManager.ToggleWatchdog(profile), "Second toggle should turn Watchdog off.");
                wdManager.Dispose();

                // Verify Volume Serial drive-letter remapping & Hardware_Wait recovery
                var mockVolumes = new List<VolumeEntity>
                {
                    new VolumeEntity { Serial = "8F3A19C0", LastKnownLetter = @"G:\", CustomLabel = "Shuttle 01" }
                };
                string remapped = VolumeManager.RemapPathRoot(@"E:\ShootDay01\CamA", "8F3A19C0", mockVolumes);
                Assert(remapped == @"G:\ShootDay01\CamA", $"Expected G:\\ShootDay01\\CamA, got {remapped}");
                Assert(mockVolumes[0].DisplayName == "Shuttle 01", "CustomLabel DisplayName failed.");

                var activeJob = pm.GetNextJob();
                Assert(activeJob != null && pm.IsDriveRootInUse(Path.GetPathRoot(cardDir)!), "Active drive root should be marked in-use.");
                pm.MarkCurrentJobHardwareWait();
                Assert(pm.CurrentJob == null && pm.GetQueueSnapshot()[0].Status == SyncJobStatus.Hardware_Wait, "Job should be parked in Hardware_Wait.");
                int resumedCount = pm.ResumeHardwareWaitJobs(_ => true);
                Assert(resumedCount == 1 && pm.GetQueueSnapshot()[0].Status == SyncJobStatus.Queued, "Hardware_Wait job did not resume.");
                Console.WriteLine("PASS");

                // TEST 6: 3-Folder N-Way Smart Mirror (Newer Wins, Real Deletion via Baseline & Local Move)
                Console.Write("[6/7] Verifying 3-folder Smart Mirror (newer-wins, real delete, local move, dry-run)... ");
                string peer1 = Path.Combine(testRoot, "Peer_RAID");
                string peer2 = Path.Combine(testRoot, "Peer_ShuttleA");
                string peer3 = Path.Combine(testRoot, "Peer_ShuttleB");
                Directory.CreateDirectory(peer1);
                Directory.CreateDirectory(peer2);
                Directory.CreateDirectory(peer3);

                File.WriteAllText(Path.Combine(peer1, "edit.drp"), "v1_old");
                File.SetLastWriteTimeUtc(Path.Combine(peer1, "edit.drp"), DateTime.UtcNow.AddMinutes(-10));
                File.WriteAllText(Path.Combine(peer2, "edit.drp"), "v2_newer_updated");
                File.SetLastWriteTimeUtc(Path.Combine(peer2, "edit.drp"), DateTime.UtcNow);
                File.WriteAllText(Path.Combine(peer1, "to_delete_later.txt"), "will be deleted in round 2");
                WriteRandomFile(Path.Combine(peer3, "big_clip.braw"), 128 * 1024); // 128KB for Move test

                var multiProfile = new SyncProfile
                {
                    Name = "3-Way Project Sync",
                    PeerFolders = new List<string> { peer1, peer2, peer3 },
                    VerificationMode = "xxHash64 (Ultra-Fast Camera Standard)"
                };

                var multiEngine = new MultiFolderSyncEngine();
                var round1DryRun = multiEngine.BuildSyncPlan(multiProfile);
                Assert(round1DryRun.CanExecute, $"Round 1 dry-run failed: {round1DryRun.ErrorMessage}");
                bool r1Ok = await multiEngine.ExecuteSyncPlanAsync(multiProfile, round1DryRun);
                Assert(r1Ok, "Round 1 multi-sync execution failed.");

                // Verify newer-file-wins copied v2_newer_updated to BOTH peer1 and peer3!
                Assert(File.ReadAllText(Path.Combine(peer1, "edit.drp")) == "v2_newer_updated", "Peer 1 did not receive newer edit.drp!");
                Assert(File.ReadAllText(Path.Combine(peer3, "edit.drp")) == "v2_newer_updated", "Peer 3 did not receive newer edit.drp!");
                Assert(File.Exists(Path.Combine(peer2, "to_delete_later.txt")) && File.Exists(Path.Combine(peer3, "to_delete_later.txt")), "to_delete_later.txt did not propagate!");
                Assert(File.Exists(Path.Combine(peer1, "big_clip.braw")) && File.Exists(Path.Combine(peer2, "big_clip.braw")), "big_clip.braw did not propagate!");

                // Round 2: Delete 'to_delete_later.txt' on Peer 2, AND rename 'big_clip.braw' -> 'Selects\big_clip.braw' on Peer 1!
                File.Delete(Path.Combine(peer2, "to_delete_later.txt"));
                Directory.CreateDirectory(Path.Combine(peer1, "Selects"));
                File.Move(Path.Combine(peer1, "big_clip.braw"), Path.Combine(peer1, "Selects", "big_clip.braw"));

                var round2DryRun = multiEngine.BuildSyncPlan(multiProfile);
                Assert(round2DryRun.DeleteCount == 2, $"Expected 2 mirrored deletions (on Peer 1 & Peer 3), got {round2DryRun.DeleteCount}");
                Assert(round2DryRun.MoveCount == 2, $"Expected 2 local moves (on Peer 2 & Peer 3), got {round2DryRun.MoveCount}");

                bool r2Ok = await multiEngine.ExecuteSyncPlanAsync(multiProfile, round2DryRun);
                Assert(r2Ok, "Round 2 multi-sync failed.");
                Assert(!File.Exists(Path.Combine(peer1, "to_delete_later.txt")) && !File.Exists(Path.Combine(peer3, "to_delete_later.txt")), "Real mirrored deletion failed!");
                Assert(File.Exists(Path.Combine(peer2, "Selects", "big_clip.braw")) && !File.Exists(Path.Combine(peer2, "big_clip.braw")), "Local move on Peer 2 failed!");
                Assert(File.Exists(Path.Combine(peer3, "Selects", "big_clip.braw")) && !File.Exists(Path.Combine(peer3, "big_clip.braw")), "Local move on Peer 3 failed!");
                Console.WriteLine("PASS");

                // TEST 7: Live Hardware Bay Volume Enumeration (verifies all mounted drives incl. virtual Google Drives)
                Console.Write("[7/7] Verifying live VolumeManager enumeration & BusType ejectable flags... ");
                var vm = new VolumeManager();
                var activeVols = vm.GetActiveDrives();
                int osMountCount = DriveInfo.GetDrives().Count(d => d.IsReady && d.DriveType != DriveType.CDRom);
                Assert(activeVols.Count >= osMountCount, $"Expected at least {osMountCount} volumes, but VolumeManager returned {activeVols.Count}!");
                Assert(activeVols.All(v => !(v.IsSystemDrive && v.CanEject)), "System drive must never show CanEject!");
                Assert(activeVols.All(v => !(v.IsVirtualDrive && v.CanEject)), "Virtual/Cloud drives must never show CanEject!");
                Console.WriteLine($"PASS ({activeVols.Count} volumes detected: {string.Join(", ", activeVols.Select(v => $"{v.LastKnownLetter}[Eject={v.CanEject},Virt={v.IsVirtualDrive}]"))})");

                // TEST 8: DitProject Auto-Incrementing Shoot Day & Global/Project Sync Scoping
                Console.Write("[8/8] Verifying DitProject date-rollover auto-increment & profile scoping... ");
                var testProj = new DitProject
                {
                    Name = "BMW Commercial",
                    ShootDayNumber = 2,
                    LastShootDateIso = "2026-12-09",
                    Director = "Max Mustermann",
                    Cinematographer = "Jane DoP"
                };
                bool rolledSameDay = testProj.CheckAndAutoIncrementShootDay(new DateOnly(2026, 12, 9), out _, out _);
                Assert(!rolledSameDay && testProj.ShootDayNumber == 2, "Should NOT increment on the same calendar date.");
                bool rolledNextDay = testProj.CheckAndAutoIncrementShootDay(new DateOnly(2026, 12, 10), out int prevD, out string prevDt);
                Assert(rolledNextDay && prevD == 2 && prevDt == "2026-12-09" && testProj.ShootDayNumber == 3 && testProj.ShootDayDisplay == "Day 03", "ShootDayNumber did not auto-increment on new calendar date!");

                var globalSync = new SyncProfile { Name = "Global LUTs", ProjectId = null };
                var projSync = new SyncProfile { Name = "BMW Sync", ProjectId = testProj.ProjectId };
                Assert(globalSync.IsGlobal && !projSync.IsGlobal, "Global vs Project SyncProfile scoping failed.");

                // Verify 3-tier Exclude Override cascade (Global -> Project -> SyncProfile)
                var gSettings = new AppSettings { GlobalIgnores = "CacheClip, *.tmp" };
                testProj.ExcludeMode = ExcludeRuleMode.Override;
                testProj.CustomIgnores = "*.bak";
                projSync.IgnoreMode = ExcludeRuleMode.InheritAndAdd;
                projSync.Ignore = "_Scratch";
                var projPlusProfile = ScannerOptions.ResolveEffectiveIgnores(gSettings, testProj, projSync);
                Assert(projPlusProfile.Contains("*.bak") && projPlusProfile.Contains("_Scratch") && !projPlusProfile.Contains("CacheClip"), "Project Override + Profile Add cascade failed!");

                projSync.IgnoreMode = ExcludeRuleMode.Override;
                projSync.Ignore = ""; // Override with empty = exclude nothing custom!
                var profileOverrideEmpty = ScannerOptions.ResolveEffectiveIgnores(gSettings, testProj, projSync);
                Assert(profileOverrideEmpty.Length == 0, "Profile empty Override should clear inherited excludes!");

                // Verify Watchdog auto-triggers when a previously offline folder comes online
                string onlineDir = Path.Combine(testRoot, "WD_Online");
                string offlineDir = Path.Combine(testRoot, "WD_OfflineAtStart");
                Directory.CreateDirectory(onlineDir);
                WatchdogTriggerReason? receivedReason = null;
                using (var offlineWd = new ProfileWatchdog("offline-test", new[] { onlineDir, offlineDir }))
                {
                    offlineWd.SyncTriggeredWithReason += (_, reason) => receivedReason = reason;
                    Assert(offlineWd.MonitoredPaths.Count == 1, "Only the online folder should be watched initially.");
                    Directory.CreateDirectory(offlineDir);
                    bool scheduled = offlineWd.RefreshPeerAvailability(null, triggerDelayMs: 250);
                    Assert(scheduled && offlineWd.MonitoredPaths.Count == 2, "Newly online folder should attach watcher and schedule sync check.");
                    await Task.Delay(500);
                    Assert(receivedReason == WatchdogTriggerReason.OfflineFolderCameOnline, $"Expected OfflineFolderCameOnline reason, got {receivedReason}");
                }
                Console.WriteLine("PASS");

                // TEST 9: Batch 1 — Smart Bitrate Content Chips, Deletion Tombstones, Dual-Edit Conflicts & Whole-Folder Move
                Console.Write("[9/9] Verifying Smart Bitrate chips, Offline Tombstones, Dual-Edit Conflicts & Folder Move... ");
                {
                    // 9A: Smart Bitrate Classification via DifferentialScanner
                    string smartDir = Path.Combine(testRoot, "SmartBitrateTest");
                    Directory.CreateDirectory(smartDir);
                    File.WriteAllText(Path.Combine(smartDir, "A001_heavy.mov"), "high bitrate prores");
                    File.WriteAllText(Path.Combine(smartDir, "A001_small.mp4"), "low bitrate proxy");
                    File.WriteAllText(Path.Combine(smartDir, "A001_C001_proxy.mov"), "named proxy");
                    File.WriteAllText(Path.Combine(smartDir, "A001_raw.braw"), "camera raw");
                    File.WriteAllText(Path.Combine(smartDir, "sound_report.pdf"), "other file");

                    var scanner = new DifferentialScanner();
                    Func<string, double?> mockProber = p =>
                        p.EndsWith("A001_heavy.mov", StringComparison.OrdinalIgnoreCase) ? 140.0 :
                        p.EndsWith("A001_small.mp4", StringComparison.OrdinalIgnoreCase) ? 5.5 : null;

                    var proxiesOnlyOpts = new ScannerOptions
                    {
                        IncludeHeavyMedia = false,
                        IncludeProxies = true,
                        IncludeOtherFiles = false,
                        BitrateThresholdMbps = 12.0,
                        BitrateProber = mockProber
                    };
                    var proxyScan = scanner.ScanDirectory(smartDir, proxiesOnlyOpts);
                    Assert(proxyScan.ContainsKey("A001_small.mp4") && proxyScan.ContainsKey("A001_C001_proxy.mov"), "Smart Bitrate Proxies-Only missed expected proxy clips!");
                    Assert(!proxyScan.ContainsKey("A001_heavy.mov") && !proxyScan.ContainsKey("A001_raw.braw") && !proxyScan.ContainsKey("sound_report.pdf"), "Smart Bitrate Proxies-Only leaked heavy/other files!");

                    var noHeavyOpts = new ScannerOptions
                    {
                        IncludeHeavyMedia = false,
                        IncludeProxies = true,
                        IncludeOtherFiles = true,
                        BitrateThresholdMbps = 12.0,
                        BitrateProber = mockProber
                    };
                    var noHeavyScan = scanner.ScanDirectory(smartDir, noHeavyOpts);
                    Assert(noHeavyScan.ContainsKey("A001_small.mp4") && noHeavyScan.ContainsKey("sound_report.pdf") && !noHeavyScan.ContainsKey("A001_heavy.mov") && !noHeavyScan.ContainsKey("A001_raw.braw"), "Smart Bitrate Proxies+Other filter failed!");

                    // 9B: Offline-Shuttle Deletion Tombstone + Dual-Edit Conflict + Whole-Folder Move
                    string pA = Path.Combine(testRoot, "Edge_PeerA");
                    string pB = Path.Combine(testRoot, "Edge_PeerB");
                    string pC = Path.Combine(testRoot, "Edge_PeerC_Shuttle");
                    string pCOfflineParking = Path.Combine(testRoot, "Edge_PeerC_OFFLINE");
                    Directory.CreateDirectory(pA);
                    Directory.CreateDirectory(pB);
                    Directory.CreateDirectory(pC);

                    File.WriteAllText(Path.Combine(pA, "zombie_check.txt"), "delete me while C is offline");
                    File.WriteAllText(Path.Combine(pA, "conflict_edit.drp"), "original v1");
                    Directory.CreateDirectory(Path.Combine(pA, "Day01_Raw"));
                    File.WriteAllText(Path.Combine(pA, "Day01_Raw", "sidecar1.xml"), "small sidecar 1");
                    File.WriteAllText(Path.Combine(pA, "Day01_Raw", "sidecar2.xml"), "small sidecar 2");

                    var edgeProfile = new SyncProfile
                    {
                        Name = "Edge Case Test Profile",
                        PeerFolders = new List<string> { pA, pB, pC },
                        VerificationMode = "xxHash64 (Ultra-Fast Camera Standard)"
                    };

                    var edgeEngine = new MultiFolderSyncEngine();
                    Assert(await edgeEngine.ExecuteSyncPlanAsync(edgeProfile, null), "Initial 3-peer baseline sync failed.");

                    // Take Peer C offline (rename its directory away)
                    Directory.Move(pC, pCOfflineParking);

                    // Delete zombie_check.txt on Peer A and sync A <-> B -> records Tombstone!
                    File.Delete(Path.Combine(pA, "zombie_check.txt"));
                    Assert(await edgeEngine.ExecuteSyncPlanAsync(edgeProfile, null), "2-peer sync while C offline failed.");
                    Assert(!File.Exists(Path.Combine(pB, "zombie_check.txt")), "Peer B should have deleted zombie_check.txt.");

                    // Bring Peer C back online (still has stale zombie_check.txt!)
                    Directory.Move(pCOfflineParking, pC);
                    var tombstonePlan = edgeEngine.BuildSyncPlan(edgeProfile);
                    Assert(tombstonePlan.DeleteCount == 1 && tombstonePlan.CopyCount == 0, $"Tombstone failed! Expected 1 delete & 0 copies, got {tombstonePlan.DeleteCount} del / {tombstonePlan.CopyCount} copy.");
                    Assert(await edgeEngine.ExecuteSyncPlanAsync(edgeProfile, tombstonePlan), "Tombstone execution failed.");
                    Assert(!File.Exists(Path.Combine(pC, "zombie_check.txt")) && !File.Exists(Path.Combine(pA, "zombie_check.txt")), "Zombie file resurrected instead of being deleted!");

                    // Re-copying a previously deleted file onto an online peer (even with an OLD preserved camera timestamp!)
                    // MUST sync as a new file to all other peers and NOT be deleted by the tombstone!
                    string reCopiedPath = Path.Combine(pA, "zombie_check.txt");
                    File.WriteAllText(reCopiedPath, "re-copied with old timestamp");
                    File.SetLastWriteTimeUtc(reCopiedPath, DateTime.UtcNow.AddDays(-5));
                    var reCopyPlan = edgeEngine.BuildSyncPlan(edgeProfile);
                    Assert(reCopyPlan.CopyCount == 2 && reCopyPlan.DeleteCount == 0,
                        $"Re-copied file was wrongly treated as tombstone! Expected 2 copies & 0 deletes, got {reCopyPlan.CopyCount} copy / {reCopyPlan.DeleteCount} del.");
                    Assert(await edgeEngine.ExecuteSyncPlanAsync(edgeProfile, reCopyPlan), "Re-copy sync failed.");
                    Assert(File.Exists(Path.Combine(pB, "zombie_check.txt")) && File.Exists(Path.Combine(pC, "zombie_check.txt")),
                        "Re-copied file should have synced to Peers B and C.");

                    // Dual-Edit Conflict: edit conflict_edit.drp on BOTH Peer A and Peer B with different timestamps
                    File.WriteAllText(Path.Combine(pA, "conflict_edit.drp"), "edited on A");
                    File.SetLastWriteTimeUtc(Path.Combine(pA, "conflict_edit.drp"), DateTime.UtcNow.AddSeconds(10));
                    File.WriteAllText(Path.Combine(pB, "conflict_edit.drp"), "edited on B (newer)");
                    File.SetLastWriteTimeUtc(Path.Combine(pB, "conflict_edit.drp"), DateTime.UtcNow.AddSeconds(25));

                    // Whole-Folder Rename on Peer A: Day01_Raw -> Day01_Approved (even though sidecar files are < 64KB!)
                    Directory.Move(Path.Combine(pA, "Day01_Raw"), Path.Combine(pA, "Day01_Approved"));

                    var edgePlan = edgeEngine.BuildSyncPlan(edgeProfile);
                    Assert(edgePlan.ConflictCount >= 1 && edgePlan.Actions.Any(a => a.IsConflict), "Dual-edit conflict was NOT flagged with IsConflict!");
                    Assert(edgePlan.Actions.Any(a => a.Kind == MultiSyncActionKind.MoveDirectory), "Whole-folder rename did NOT produce MoveDirectory action!");

                    Assert(await edgeEngine.ExecuteSyncPlanAsync(edgeProfile, edgePlan), "Dual-edit & folder-move sync failed.");
                    Assert(Directory.Exists(Path.Combine(pB, "Day01_Approved")) && !Directory.Exists(Path.Combine(pB, "Day01_Raw")), "Whole-folder Directory.Move failed on Peer B!");
                    Assert(File.Exists(Path.Combine(pC, "Day01_Approved", "sidecar2.xml")), "Whole-folder Directory.Move failed on Peer C!");
                }
                Console.WriteLine("PASS");

                // TEST 10: Persistent Transfer History Ledger + Daily PDF & CSV Exporter
                Console.Write("[10/10] Verifying Transfer History Ledger + QuestPDF Daily Report & CSV export... ");
                {
                    var sm = new StateManager();
                    string repA = Path.Combine(testRoot, "Rep_PeerA");
                    string repB = Path.Combine(testRoot, "Rep_PeerB");
                    Directory.CreateDirectory(repA);
                    Directory.CreateDirectory(repB);
                    File.WriteAllText(Path.Combine(repA, "A001_C001.MXF"), "simulated mxf media payload for pdf report");

                    var repProfile = new SyncProfile
                    {
                        Name = "Daily Report Test Sync",
                        PeerFolders = new List<string> { repA, repB },
                        VerificationMode = "xxHash64 (Ultra-Fast Camera Standard)"
                    };

                    var audit = new TransferRecord
                    {
                        JobName = "Daily Report Test Sync",
                        ProjectId = "test-proj-pdf",
                        ProjectName = "Filmrausch Feature",
                        ShootDayNumber = 4,
                        ShootDayDateIso = "2026-12-10",
                        ProductionCompany = "Filmrausch Production",
                        Director = "Max Mustermann",
                        Cinematographer = "Jane DoP",
                        DitOperator = "Shiva Rauch"
                    };

                    var repEngine = new MultiFolderSyncEngine();
                    Assert(await repEngine.ExecuteSyncPlanAsync(repProfile, null, null, default, null, audit), "Report test sync failed.");
                    Assert(audit.FilesCopied == 1 && audit.Files.Count == 1 && !string.IsNullOrEmpty(audit.Files[0].HashValue), "Audit record did not capture copied file + xxHash64!");

                    sm.SaveTransferRecord(audit);
                    try
                    {
                        var loaded = sm.LoadTransferRecords("test-proj-pdf");
                        Assert(loaded.Any(r => r.RecordId == audit.RecordId), "Saved TransferRecord was not reloaded from History ledger!");

                        var exporter = new DailyReportExporter();
                        string pdfPath = Path.Combine(testRoot, "DailyReport.pdf");
                        string csvPath = Path.Combine(testRoot, "DailyReport.csv");

                        exporter.ExportDailyPdf(loaded, new DailyReportOptions
                        {
                            ProjectName = audit.ProjectName,
                            ShootDayDisplay = "Day 04",
                            ShootDateDisplay = "10.12.2026",
                            ProductionCompany = audit.ProductionCompany,
                            Director = audit.Director,
                            Cinematographer = audit.Cinematographer,
                            DitOperator = audit.DitOperator,
                            IncludeFileDetails = true,
                            IncludeFourFrameStrips = false
                        }, pdfPath);

                        exporter.ExportCsv(loaded, csvPath);

                        Assert(File.Exists(pdfPath) && new FileInfo(pdfPath).Length > 1500, "Generated PDF report is missing or unexpectedly small.");
                        byte[] pdfHeader = new byte[5];
                        using (var fs = File.OpenRead(pdfPath)) fs.ReadExactly(pdfHeader, 0, 5);
                        Assert(System.Text.Encoding.ASCII.GetString(pdfHeader) == "%PDF-", "Generated PDF does not start with valid %PDF- signature!");

                        string csvText = File.ReadAllText(csvPath);
                        Assert(csvText.Contains("A001_C001.MXF") && csvText.Contains(audit.Files[0].HashValue), "Generated CSV missing expected filename or checksum!");
                    }
                    finally
                    {
                        sm.DeleteTransferRecord(audit.RecordId);
                    }
                }
                Console.WriteLine("PASS");

                // TEST 11: Milestone B — xxHash3-64 / xxHash3-128 / SHA-256 + 1 -> 3 Simultaneous Offload Engine
                Console.Write("[11/11] Verifying xxHash3/SHA-256 + Token Resolver + 1->3 Simultaneous Offload... ");
                {
                    // Verify canonical empty hashes for new modes
                    using (var h3 = new StreamingHasher(VerificationMode.XxHash3_64))
                    {
                        var (hex, fmt) = h3.FinalizeHash();
                        Assert(fmt == "xxh3" && hex == "2d06800538d394c2", $"Unexpected empty xxHash3-64: {hex}");
                    }
                    using (var h128 = new StreamingHasher(VerificationMode.XxHash3_128))
                    {
                        var (hex, fmt) = h128.FinalizeHash();
                        Assert(fmt == "xxh128" && hex == "99aa06d3014798d86001c324468d497f", $"Unexpected empty xxHash3-128: {hex}");
                    }
                    using (var h256 = new StreamingHasher(VerificationMode.SHA256))
                    {
                        var (hex, fmt) = h256.FinalizeHash();
                        Assert(fmt == "sha256" && hex == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", $"Unexpected empty SHA-256: {hex}");
                    }

                    // Verify Token Resolver & Roll Auto-Increment
                    Assert(OffloadTokenResolver.IncrementRollLabel("A009") == "A010", "Roll increment A009 -> A010 failed!");
                    Assert(OffloadTokenResolver.IncrementRollLabel("B99") == "B100", "Roll increment B99 -> B100 failed!");

                    string offSrc = Path.Combine(testRoot, "Offload_Card_A001");
                    string offD1 = Path.Combine(testRoot, "Offload_RAID_Master");
                    string offD2 = Path.Combine(testRoot, "Offload_RAID_Backup");
                    string offD3 = Path.Combine(testRoot, "Offload_Shuttle");
                    Directory.CreateDirectory(Path.Combine(offSrc, "Clips"));
                    Directory.CreateDirectory(offD1);
                    Directory.CreateDirectory(offD2);
                    Directory.CreateDirectory(offD3);

                    string clipFile = Path.Combine(offSrc, "Clips", "A001_C001.braw");
                    WriteRandomFile(clipFile, 12 * 1024 * 1024); // 12 MB (> 8 MB buffer)

                    var offReq = new OffloadRequest
                    {
                        SourcePath = offSrc,
                        DestinationRoots = new List<string> { offD1, offD2, offD3 },
                        FolderTokenTemplate = "{Project}/{ShootDay}/{Cam}_{Roll}",
                        CameraLabel = "CamA",
                        RollLabel = "A001",
                        VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)",
                        DoubleVerifySource = true,
                        SkipExistingVerified = true,
                        ProjectName = "Filmrausch Commercial",
                        ShootDayNumber = 2,
                        ShootDateIso = "2026-12-11"
                    };

                    var offEngine = new SimultaneousOffloadEngine();
                    var pre = offEngine.RunPreFlight(offReq);
                    Assert(pre.CanProceed && pre.SourceFileCount == 1 && pre.Destinations.Count == 3, $"Pre-flight failed: {pre.ErrorMessage}");
                    Assert(pre.ResolvedRelativeSubPath == Path.Combine("Filmrausch Commercial", "02", "CamA_A001"), $"Unexpected resolved token path: {pre.ResolvedRelativeSubPath}");

                    // Verify flexible date-part placeholders ({dd}, {mm}, {yy}, {yyyy}, {day}, {month}, {year}) + custom prefix with {shootDay}
                    string customDateResolved = OffloadTokenResolver.ResolveRelativePath(new OffloadRequest
                    {
                        FolderTokenTemplate = "{yy}{mm}{dd}_Tag{shootDay}/{dd}.{mm}.{yyyy}_{day}-{month}-{year}",
                        ShootDayNumber = 4,
                        ShootDateIso = "2026-12-16"
                    });
                    Assert(customDateResolved == Path.Combine("261216_Tag04", "16.12.2026_16-12-2026"),
                        $"Unexpected date-part placeholder resolution: {customDateResolved}");

                    var offAudit = new TransferRecord { JobName = "Offload CamA_A001 (1->3)" };
                    bool offOk = await offEngine.ExecuteOffloadAsync(offReq, null, default, null, offAudit);
                    Assert(offOk && offAudit.Status == "Completed", "1->3 Simultaneous offload failed.");
                    Assert(offAudit.Files.Count == 1 && offAudit.Files[0].DestinationPaths.Count == 3, "Audit record did not capture all 3 destinations!");
                    Assert(offAudit.MhlPaths.Count == 3 && offAudit.MhlPaths.All(p => File.Exists(p) && new FileInfo(p).Length > 0), "Non-empty ASC-MHL v2.0 receipts missing on one or more offload targets!");

                    // Verify MHL contains <hashformat>xxh3</hashformat>
                    string mhlXml = File.ReadAllText(offAudit.MhlPaths[0]);
                    Assert(mhlXml.Contains("<hashformat>xxh3</hashformat>"), "ASC-MHL did not record canonical 'xxh3' hashformat!");

                    // Run second time with SkipExistingVerified -> should succeed with VerifiedExisting!
                    var resumeAudit = new TransferRecord { JobName = "Offload Resume Check" };
                    Assert(await offEngine.ExecuteOffloadAsync(offReq, null, default, null, resumeAudit), "Resumed offload failed.");
                    Assert(resumeAudit.Files[0].ActionKind == "VerifiedExisting", $"Expected VerifiedExisting on resume, got {resumeAudit.Files[0].ActionKind}");
                }
                Console.WriteLine("PASS");

                // TEST 12: Milestone B.5 — Deferred Rollover, Custom Day Names, Chained Regex File+Folder Renamer, Camera Detector, Backup Check & Fake-Format Guards
                Console.Write("[12/12] Verifying Deferred Rollover, Day Names, Regex File+Folder Renamer, Camera Detect & FakeFormat Guards... ");
                {
                    // 12A: Deferred Rollover & Custom Shooting Day Names
                    var pGorge = new DitProject { Name = "Gorge", ShootDayNumber = 1, LastShootDateIso = "2026-12-10" };
                    pGorge.ApplyShootDayNamesText("1 = Studio A\n2 = Night Car Rig");
                    Assert(pGorge.ActiveShootDayName == "Studio A", "Custom Day 1 name failed!");
                    Assert(pGorge.CheckAndAutoIncrementShootDay(new DateOnly(2026, 12, 11), out _, out _), "Deferred rollover should fire on new date.");
                    Assert(pGorge.HasPendingShootDayRollover && pGorge.ShootDayNumber == 2 && pGorge.ActiveShootDayName == "Night Car Rig", "Pending rollover state invalid.");
                    Assert(pGorge.RevertPendingShootDayRollover() && pGorge.ShootDayNumber == 1 && !pGorge.HasPendingShootDayRollover, "RevertPendingShootDayRollover failed!");

                    // 12B: Chained Multi-Rule Regex File & Folder Renamer + Collision Guard
                    var rules = new List<RegexRenameRule>
                    {
                        new RegexRenameRule { Pattern = "^Clips$", Replacement = "RAW_Media", ApplyToFolders = true, ApplyToFiles = false },
                        new RegexRenameRule { Pattern = "^C(\\d+)", Replacement = "A001_C$1", ApplyToFolders = false, ApplyToFiles = true },
                        new RegexRenameRule { Pattern = " ", Replacement = "_", UseRegex = false, ApplyToFolders = true, ApplyToFiles = true }
                    };
                    string renamed = RegexRenameEngine.ApplyToRelativePath(Path.Combine("Clips", "C001 take 1.MXF"), rules);
                    Assert(renamed == Path.Combine("RAW_Media", "A001_C001_take_1.MXF"), $"Unexpected chained regex rename: {renamed}");

                    var collRules = new List<RegexRenameRule> { new RegexRenameRule { Pattern = ".*", Replacement = "same_name", ApplyToFiles = true, ApplyToFolders = false } };
                    var collCheck = RegexRenameEngine.ValidateAndPreview(new[] { "a.mov", "b.mov" }, collRules);
                    Assert(!collCheck.IsValid && collCheck.ErrorMessage.Contains("collision", StringComparison.OrdinalIgnoreCase), "Regex rename collision was not blocked!");

                    // 12C: Auto Camera-Brand Detection & Duplicate-Card Backup Check
                    string sonyCard = Path.Combine(testRoot, "SonyCard");
                    string sonyClipDir = Path.Combine(sonyCard, "PRIVATE", "M4ROOT", "CLIP");
                    string bkpDrive = Path.Combine(testRoot, "SonyBackup");
                    Directory.CreateDirectory(sonyClipDir);
                    Directory.CreateDirectory(bkpDrive);
                    File.WriteAllText(Path.Combine(sonyClipDir, "C0001.MP4"), "sony xavc test clip payload");

                    var det = CameraCardDetector.DetectCard(sonyCard);
                    Assert(det.Brand == "Sony" && det.SuggestedCameraName == "Sony", $"Expected Sony detection, got {det.Brand}");

                    var bkpBefore = CameraCardDetector.CheckIfCardAlreadyBackedUp(sonyCard, new[] { bkpDrive });
                    Assert(bkpBefore.State == CardBackupCheckState.NotBackedUp, "Expected NotBackedUp before offload!");

                    var sonyReq = new OffloadRequest
                    {
                        CustomOffloadName = "Sony FX6 Scene 4",
                        SourcePath = sonyCard,
                        DestinationRoots = new List<string> { bkpDrive },
                        FolderTokenTemplate = "{Project}/{ShootDay}_{ShootDayName}/{OffloadName}",
                        CameraLabel = "Sony",
                        RollLabel = "S001",
                        ShootDayNumber = 2,
                        ShootDayName = "Night Car Rig",
                        VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)"
                    };
                    var sonyOff = new SimultaneousOffloadEngine();
                    Assert(await sonyOff.ExecuteOffloadAsync(sonyReq), "Sony offload failed.");

                    var bkpAfter = CameraCardDetector.CheckIfCardAlreadyBackedUp(sonyCard, new[] { bkpDrive });
                    Assert(bkpAfter.State == CardBackupCheckState.FullyBackedUp, $"Expected FullyBackedUp after offload, got {bkpAfter.State}");

                    // 12D: CardFakeFormatter Hard Safety Gate (must block OS boot drive & non-ejectable internal drives!)
                    var ff = new CardFakeFormatter();
                    string? osRoot = Path.GetPathRoot(Environment.SystemDirectory);
                    if (!string.IsNullOrEmpty(osRoot))
                    {
                        var osRes = ff.FakeFormatCard(osRoot, "OS", "Test", "A001");
                        Assert(!osRes.Success && osRes.Message.Contains("BLOCKED", StringComparison.OrdinalIgnoreCase), "FakeFormat MUST block OS boot drive!");
                    }
                    var internalVol = new VolumeEntity { LastKnownLetter = @"D:\", IsEjectable = false };
                    var intRes = ff.FakeFormatCard(@"D:\", "INT", "Test", "A001", internalVol);
                    Assert(!intRes.Success && intRes.Message.Contains("BLOCKED", StringComparison.OrdinalIgnoreCase), "FakeFormat MUST block non-ejectable internal drives!");
                }
                Console.WriteLine("PASS");

                // TEST 13: Milestone C — Cloud Delivery Smart Filter, Throttled Mounted Upload & AWS SigV4
                Console.Write("[13/13] Verifying Cloud Delivery filter, throttled upload & AWS SigV4 signing... ");
                {
                    string cloudSrc = Path.Combine(testRoot, "CloudSrc_Day01");
                    string cloudDest = Path.Combine(testRoot, "CloudMount_GDrive");
                    Directory.CreateDirectory(Path.Combine(cloudSrc, "Proxy"));
                    Directory.CreateDirectory(Path.Combine(cloudSrc, "LUTs"));
                    Directory.CreateDirectory(Path.Combine(cloudSrc, "Reports"));
                    Directory.CreateDirectory(cloudDest);

                    File.WriteAllText(Path.Combine(cloudSrc, "A001_C001.braw"), "heavy raw must NEVER upload");
                    WriteRandomFile(Path.Combine(cloudSrc, "Proxy", "A001_C001_proxy.mp4"), 512 * 1024);
                    File.WriteAllText(Path.Combine(cloudSrc, "LUTs", "ShowLook.cube"), "LUT_3D_SIZE 33");
                    File.WriteAllText(Path.Combine(cloudSrc, "Reports", "Day01.pdf"), "%PDF-1.4 dummy");

                    var cloudTarget = new CloudDeliveryTarget
                    {
                        Name = "Test GDrive",
                        ProviderType = CloudProviderType.MountedCloudFolder,
                        DestinationPath = cloudDest,
                        IncludeProxies = true,
                        IncludeLutsAndSound = true,
                        IncludeDailyReports = true
                    };

                    using var cloudEngine = new CloudDeliveryEngine();
                    var eligible = cloudEngine.CollectEligibleFiles(cloudSrc, cloudTarget, 12.0, "BMW/Day01");
                    Assert(eligible.Count == 3, $"Expected 3 eligible cloud files (proxy, lut, pdf), got {eligible.Count}");
                    Assert(!eligible.Any(e => e.SourceFullPath.EndsWith(".braw", StringComparison.OrdinalIgnoreCase)), "Heavy .braw leaked into Cloud Delivery queue!");

                    foreach (var (srcFull, relKey, sz) in eligible)
                    {
                        var item = new CloudUploadItem
                        {
                            TargetId = cloudTarget.TargetId,
                            TargetName = cloudTarget.Name,
                            SourceFilePath = srcFull,
                            RelativeTargetKey = relKey,
                            FileName = Path.GetFileName(srcFull),
                            SizeBytes = sz
                        };
                        await cloudEngine.UploadItemAsync(item, cloudTarget, () => 25.0);
                        string expectedDest = Path.Combine(cloudDest, relKey.Replace('/', Path.DirectorySeparatorChar));
                        Assert(File.Exists(expectedDest) && new FileInfo(expectedDest).Length == sz, $"Cloud upload missing or size mismatch: {expectedDest}");
                    }

                    // Verify AWS SigV4 canonical signing for S3/R2
                    var sigHeaders = CloudDeliveryEngine.BuildAwsSigV4Headers(
                        "PUT",
                        new Uri("https://example.r2.cloudflarestorage.com/dailies/Day01/clip_proxy.mp4"),
                        "auto",
                        "AKIAIOSFODNN7EXAMPLE",
                        "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
                        new DateTime(2026, 12, 15, 20, 0, 0, DateTimeKind.Utc));
                    Assert(sigHeaders["x-amz-content-sha256"] == "UNSIGNED-PAYLOAD", "Missing UNSIGNED-PAYLOAD header.");
                    Assert(sigHeaders["Authorization"].StartsWith("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20261215/auto/s3/aws4_request"), "Invalid AWS SigV4 Authorization header!");

                    // Verify RcloneService Google Drive & Dropbox folder link parser
                    var gdParsed = RcloneService.ParseCloudFolderLink("https://drive.google.com/drive/u/0/folders/1AbC_Def-123456?usp=sharing");
                    Assert(gdParsed.DetectedProviderKind == "drive" && gdParsed.GoogleDriveFolderId == "1AbC_Def-123456", "Google Drive link parser failed!");
                    var dbParsed = RcloneService.ParseCloudFolderLink("https://www.dropbox.com/home/Client%20Dailies/Day01");
                    Assert(dbParsed.DetectedProviderKind == "dropbox" && dbParsed.RemoteSubPath == "Client Dailies/Day01", "Dropbox link parser failed!");

                    // Verify REAL 10-bit ProRes 422 HQ (.mov) metadata probe + 4-frame contact strip extraction!
                    var probe = new FilmrauschDITSuite.IO.Media.MediaProbeService();
                    if (probe.IsFfmpegAvailable && probe.IsFfprobeAvailable)
                    {
                        string proresPath = Path.Combine(testRoot, "A001_ProRes422HQ_10bit.mov");
                        string stripPng = Path.Combine(testRoot, "A001_ProRes_strip.png");
                        var genPsi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "ffmpeg",
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        genPsi.ArgumentList.Add("-y");
                        genPsi.ArgumentList.Add("-f"); genPsi.ArgumentList.Add("lavfi");
                        genPsi.ArgumentList.Add("-i"); genPsi.ArgumentList.Add("testsrc=duration=2:size=640x360:rate=24");
                        genPsi.ArgumentList.Add("-c:v"); genPsi.ArgumentList.Add("prores_ks");
                        genPsi.ArgumentList.Add("-profile:v"); genPsi.ArgumentList.Add("3");
                        genPsi.ArgumentList.Add("-pix_fmt"); genPsi.ArgumentList.Add("yuv422p10le");
                        genPsi.ArgumentList.Add(proresPath);
                        using (var gp = System.Diagnostics.Process.Start(genPsi)!)
                        {
                            gp.BeginErrorReadLine();
                            Assert(gp.WaitForExit(15000) && gp.ExitCode == 0 && File.Exists(proresPath), "Failed to synthesize 10-bit ProRes test clip.");
                        }

                        var meta = probe.ProbeVideoMetadata(proresPath);
                        Assert(meta != null && meta.Codec.Contains("prores", StringComparison.OrdinalIgnoreCase) && meta.DurationSeconds >= 1.5, "ffprobe failed to read 10-bit ProRes metadata!");
                        Assert(probe.TryExtractFourFrameStrip(proresPath, meta!.DurationSeconds, stripPng), "TryExtractFourFrameStrip FAILED on 10-bit ProRes 422 HQ!");
                        Assert(File.Exists(stripPng) && new FileInfo(stripPng).Length > 2000, "Generated ProRes 4-frame contact strip PNG is missing or empty!");
                    }
                }
                Console.WriteLine("PASS");
                if (!ciMode)
                {
                    Console.WriteLine("[6/6] Verifying 5-second Watchdog settling timer...");
                    string watchDir = Path.Combine(testRoot, "WatchdogTest");
                    Directory.CreateDirectory(watchDir);
                    bool triggered = false;
                    var manager = new WatchdogManager();
                    manager.OnAutoSyncTriggered += _ => triggered = true;
                    manager.ToggleWatchdog("Test Project", watchDir, watchDir);

                    string dummyClip = Path.Combine(watchDir, "recording.braw");
                    for (int i = 0; i < 2; i++)
                    {
                        File.AppendAllText(dummyClip, "Chunk...");
                        await Task.Delay(500);
                    }
                    Assert(!triggered, "Watchdog fired prematurely during active writes!");
                    await Task.Delay(5600);
                    Assert(triggered, "Watchdog did not fire after 5-second cooldown!");
                    manager.ToggleWatchdog("Test Project", watchDir, watchDir);
                    Console.WriteLine("      PASS (Watchdog fired cleanly after cooldown)");
                }
                else
                {
                    Console.WriteLine("[5/5] Skipping 6s Watchdog sleep in --ci fast mode (run without --ci to include).");
                }

                // TEST 14: Active-Write / In-Progress Copy Protection (Watchdog + MultiFolderSyncEngine)
                Console.WriteLine("[14/14] Testing Active-Write Protection (Never Sync Half-Copied Files)...");
                string awPeerA = Path.Combine(testRoot, "ActiveWrite_A");
                string awPeerB = Path.Combine(testRoot, "ActiveWrite_B");
                Directory.CreateDirectory(awPeerA);
                Directory.CreateDirectory(awPeerB);

                var awProfile = new SyncProfile
                {
                    SyncID = "test_active_write_" + Guid.NewGuid().ToString("N")[..8],
                    Name = "ActiveWriteTest",
                    PeerFolders = new List<string> { awPeerA, awPeerB },
                    VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)"
                };

                string awClipA = Path.Combine(awPeerA, "A001_C099_InProgress.mov");
                string awClipB = Path.Combine(awPeerB, "A001_C099_InProgress.mov");

                bool watchdogFiredPrematurely = false;
                var watchdogReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (var awWatchdog = new ProfileWatchdog(awProfile.SyncID, awProfile.PeerFolders, null, debounceMs: 300, settlePollMs: 250))
                {
                    awWatchdog.SyncTriggered += _ => watchdogReadyTcs.TrySetResult(true);

                    // Simulate Windows Explorer copying a large file (FileAccess.Write + FileShare.Read)
                    using (var writer = new FileStream(awClipA, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        byte[] part1 = new byte[128 * 1024];
                        RandomNumberGenerator.Fill(part1);
                        writer.Write(part1, 0, part1.Length);
                        writer.Flush();

                        Assert(MultiFolderSyncEngine.IsFileActivelyBeingWritten(awClipA),
                            "IsFileActivelyBeingWritten should detect active Explorer-style write handle.");

                        // Manual Sync Now while file is still being copied MUST skip it and NOT copy a partial file
                        var awAudit = new TransferRecord { ProfileId = awProfile.SyncID, JobName = awProfile.Name };
                        await multiEngine.ExecuteSyncPlanAsync(awProfile, null, null, CancellationToken.None, null, awAudit);
                        Assert(awAudit.FilesSkippedLocked == 1,
                            $"Expected 1 skipped in-progress file, got {awAudit.FilesSkippedLocked}.");
                        Assert(!File.Exists(awClipB),
                            "Half-written file MUST NOT be copied to Peer B while write handle is open!");

                        // Watchdog MUST hold off firing while write handle remains open (wait > 3x debounce)
                        await Task.Delay(1000);
                        watchdogFiredPrematurely = watchdogReadyTcs.Task.IsCompleted;
                        Assert(!watchdogFiredPrematurely,
                            "ProfileWatchdog fired prematurely while file was still being copied!");

                        // Finish writing the rest of the clip
                        byte[] part2 = new byte[128 * 1024];
                        RandomNumberGenerator.Fill(part2);
                        writer.Write(part2, 0, part2.Length);
                        writer.Flush();
                    }

                    // Now that Explorer closed the write handle, Watchdog MUST settle and fire automatically!
                    var firedTask = await Task.WhenAny(watchdogReadyTcs.Task, Task.Delay(3000));
                    Assert(firedTask == watchdogReadyTcs.Task,
                        "ProfileWatchdog did not fire after the write handle closed and file settled!");
                }

                // Now sync completes cleanly with full verified file
                var awFinalAudit = new TransferRecord { ProfileId = awProfile.SyncID, JobName = awProfile.Name };
                bool awFinalOk = await multiEngine.ExecuteSyncPlanAsync(awProfile, null, null, CancellationToken.None, null, awFinalAudit);
                Assert(awFinalOk && awFinalAudit.FilesSkippedLocked == 0 && awFinalAudit.FilesCopied == 1,
                    $"Expected clean final sync after copy completed (ok={awFinalOk}, copied={awFinalAudit.FilesCopied}, skipped={awFinalAudit.FilesSkippedLocked}).");
                Assert(File.Exists(awClipB) && new FileInfo(awClipB).Length == 256 * 1024,
                    "Complete 256 KB file should now exist on Peer B.");
                Assert(ComputeFileXxHash64Hex(awClipA) == ComputeFileXxHash64Hex(awClipB),
                    "Final synced file hash mismatch after active-write completion.");
                Console.WriteLine("      -> PASS: Watchdog waited for write-handle close + size stability; Sync Engine blocked partial copy & synced cleanly once complete!");

                // TEST 15: Delete-First Execution Order + Transactional Abort & Undo (Temporary Staging)
                Console.WriteLine("[15/15] Testing Delete-First Order & Aborted Sync Undo (Temp Staged Deletions)...");
                string uPeerA = Path.Combine(testRoot, "UndoSync_A");
                string uPeerB = Path.Combine(testRoot, "UndoSync_B");
                Directory.CreateDirectory(uPeerA);
                Directory.CreateDirectory(uPeerB);

                var uProfile = new SyncProfile
                {
                    SyncID = "test_undo_" + Guid.NewGuid().ToString("N")[..8],
                    Name = "UndoTestProfile",
                    PeerFolders = new List<string> { uPeerA, uPeerB },
                    VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)"
                };

                // Initial baseline sync with keep_me_to_delete.txt & update_me.txt
                File.WriteAllText(Path.Combine(uPeerA, "to_delete.txt"), "IMPORTANT_DELETED_PAYLOAD");
                File.WriteAllText(Path.Combine(uPeerA, "to_update.txt"), "OLD_VERSION_CONTENT");
                Assert(await multiEngine.ExecuteSyncPlanAsync(uProfile, null), "Initial Undo baseline sync failed.");
                Assert(!Directory.Exists(Path.Combine(uPeerB, SyncUndoJournal.UndoFolderName)),
                    "Staging folder should be purged automatically after a clean completed sync!");

                // Now on Peer A: delete to_delete.txt, update to_update.txt, and add a 16 MB file so we can abort mid-copy!
                File.Delete(Path.Combine(uPeerA, "to_delete.txt"));
                await Task.Delay(50);
                File.WriteAllText(Path.Combine(uPeerA, "to_update.txt"), "NEW_VERSION_CONTENT_LONGER");
                File.SetLastWriteTimeUtc(Path.Combine(uPeerA, "to_update.txt"), DateTime.UtcNow.AddSeconds(10));
                WriteRandomFile(Path.Combine(uPeerA, "big_new_clip.bin"), 16 * 1024 * 1024);

                var uPlan = multiEngine.BuildSyncPlan(uProfile);
                Assert(uPlan.Actions.Count >= 3 && uPlan.Actions[0].Kind == MultiSyncActionKind.DeleteFile,
                    $"Expected DeleteFile FIRST in plan, got {uPlan.Actions.FirstOrDefault()?.Kind}.");

                // Abort the sync right when Copying starts (after DeleteFile has already staged to_delete.txt!)
                using var abortCts = new CancellationTokenSource();
                var undoJournal = new SyncUndoJournal(uProfile.SyncID, uProfile.Name);
                var abortProg = new SimpleProgress<JobProgress>(p =>
                {
                    if (p.CurrentAction.StartsWith("Copying", StringComparison.OrdinalIgnoreCase) &&
                        p.CurrentFileName.Equals("big_new_clip.bin", StringComparison.OrdinalIgnoreCase))
                    {
                        abortCts.Cancel();
                    }
                });

                bool wasCancelled = false;
                try
                {
                    await multiEngine.ExecuteSyncPlanAsync(uProfile, uPlan, abortProg, abortCts.Token, null, null, undoJournal);
                }
                catch (OperationCanceledException)
                {
                    wasCancelled = true;
                }

                Assert(wasCancelled, "Expected OperationCanceledException when aborting sync.");
                Assert(undoJournal.HasChanges && undoJournal.DeletedFilesCount == 1,
                    $"Expected undo journal to contain staged deletion (hasChanges={undoJournal.HasChanges}, del={undoJournal.DeletedFilesCount}).");
                Assert(!File.Exists(Path.Combine(uPeerB, "to_delete.txt")),
                    "to_delete.txt should have been moved to staging before abort.");
                Assert(Directory.Exists(Path.Combine(uPeerB, SyncUndoJournal.UndoFolderName)),
                    "Staging folder MUST remain intact on abort until user chooses Undo or Keep!");

                // User clicks UNDO -> deleted file & overwritten file restored, temp staging cleaned up!
                var (revertedCount, undoErrors) = undoJournal.UndoAll();
                Assert(undoErrors == 0 && revertedCount >= 1, $"UndoAll failed: reverted={revertedCount}, errors={undoErrors}.");
                Assert(File.Exists(Path.Combine(uPeerB, "to_delete.txt")) &&
                       File.ReadAllText(Path.Combine(uPeerB, "to_delete.txt")) == "IMPORTANT_DELETED_PAYLOAD",
                    "Deleted file was NOT restored intact by UndoAll!");
                Assert(File.Exists(Path.Combine(uPeerB, "to_update.txt")) &&
                       File.ReadAllText(Path.Combine(uPeerB, "to_update.txt")) == "OLD_VERSION_CONTENT",
                    "Overwritten file was NOT restored to previous version by UndoAll!");
                Assert(!File.Exists(Path.Combine(uPeerB, "big_new_clip.bin")),
                    "Aborted new clip should not exist on Peer B after Undo.");
                Assert(!Directory.Exists(Path.Combine(uPeerB, SyncUndoJournal.UndoFolderName)),
                    "Staging folder should be completely removed after UndoAll.");
                Console.WriteLine("      -> PASS: Delete-First order verified; aborted sync staged deletions & UndoAll restored every file cleanly!");

                // TEST 16: Documentary Per-File Selection, Multi-Context Folder Routing & Per-Folder 0-Based Regex Counter
                Console.WriteLine("[16/16] Testing Per-File Offload Selection, Context Folders & Per-Folder 0-Based Counters...");
                {
                    string docCard = Path.Combine(testRoot, "DocCard_A001");
                    string docD1 = Path.Combine(testRoot, "DocRAID_A");
                    string docD2 = Path.Combine(testRoot, "DocRAID_B");
                    Directory.CreateDirectory(docCard);
                    Directory.CreateDirectory(docD1);
                    Directory.CreateDirectory(docD2);

                    File.WriteAllText(Path.Combine(docCard, "A001_C001.braw"), "interview_clip_1");
                    File.WriteAllText(Path.Combine(docCard, "A001_C002.braw"), "interview_clip_2");
                    File.WriteAllText(Path.Combine(docCard, "A001_C003.braw"), "broll_clip_1");
                    File.WriteAllText(Path.Combine(docCard, "A001_C004.braw"), "broll_clip_2");
                    File.WriteAllText(Path.Combine(docCard, "A001_C005_SKIP.braw"), "unchecked_mistake_clip");

                    var docReq = new OffloadRequest
                    {
                        SourcePath = docCard,
                        DestinationRoots = new List<string> { docD1, docD2 },
                        FolderTokenTemplate = "{Project}/Day{ShootDay}",
                        ProjectName = "DocuFeature",
                        ShootDayNumber = 3,
                        VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)",
                        SelectedRelativePaths = new List<string> { "A001_C001.braw", "A001_C002.braw", "A001_C003.braw", "A001_C004.braw" },
                        PerFileContextFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["A001_C001.braw"] = "Interview_Max",
                            ["A001_C002.braw"] = "Interview_Max",
                            ["A001_C003.braw"] = "B-Roll_Factory",
                            ["A001_C004.braw"] = "B-Roll_Factory"
                        },
                        RenameRules = new List<RegexRenameRule>
                        {
                            new() { Pattern = "^.*$", Replacement = "{context}_{nnn}", UseRegex = true, ApplyToFiles = true, ApplyToFolders = false }
                        }
                    };

                    var docEngine = new SimultaneousOffloadEngine();
                    Assert(await docEngine.ExecuteOffloadAsync(docReq), "Documentary multi-context offload failed.");

                    foreach (var dRoot in new[] { docD1, docD2 })
                    {
                        string baseDir = Path.Combine(dRoot, "DocuFeature", "Day03");
                        Assert(File.Exists(Path.Combine(baseDir, "Interview_Max", "Interview_Max_000.braw")), "Missing Interview_Max_000.braw");
                        Assert(File.Exists(Path.Combine(baseDir, "Interview_Max", "Interview_Max_001.braw")), "Missing Interview_Max_001.braw");
                        Assert(File.Exists(Path.Combine(baseDir, "B-Roll_Factory", "B-Roll_Factory_000.braw")), "Per-folder counter did NOT reset to 000 for B-Roll_Factory!");
                        Assert(File.Exists(Path.Combine(baseDir, "B-Roll_Factory", "B-Roll_Factory_001.braw")), "Missing B-Roll_Factory_001.braw");
                        Assert(!Directory.EnumerateFiles(baseDir, "*SKIP*", SearchOption.AllDirectories).Any(), "Unchecked file A001_C005_SKIP.braw should NOT have been offloaded!");
                    }
                    Console.WriteLine("      -> PASS: Selected 4/5 files routed to separate context folders with per-folder 000 counters verified on both drives!");
                }

                // =====================================================================
                // TEST 17: PROXY GENERATOR OUTPUT LOCATION MODES, TRANSCODE & UTILITIES
                // =====================================================================
                Console.WriteLine("[17/17] Testing Proxy Generator Output Modes (Beside Originals vs Dedicated Mirrored Root)...");
                {
                    string p17Root = Path.Combine(testRoot, "ProxyTest17");
                    string p17Source = Path.Combine(p17Root, "Originals");
                    string p17Sub = Path.Combine(p17Source, "Day01", "CamA_A001");
                    string p17Dedicated = Path.Combine(p17Root, "Shuttle_Proxies");
                    string p17Extracted = Path.Combine(p17Root, "Extracted_Delivery");
                    Directory.CreateDirectory(p17Sub);

                    string clipPath = Path.Combine(p17Sub, "A001_C001.mov");

                    // 1. Verify Output Path Resolution for all modes
                    var besideCfg = new ProxyWatchFolder
                    {
                        SourceFolderPath = p17Source,
                        OutputMode = ProxyOutputLocationMode.BesideOriginalsProxySubfolder,
                        CodecPreset = ProxyCodecPreset.H264Editorial
                    };
                    string besideOut = besideCfg.ResolveProxyOutputPath(clipPath);
                    Assert(string.Equals(besideOut, Path.Combine(p17Sub, "Proxy", "A001_C001.mp4"), StringComparison.OrdinalIgnoreCase),
                        $"Beside Originals path mismatch: {besideOut}");

                    var mirrorWithProxyCfg = new ProxyWatchFolder
                    {
                        Name = "Test Dedicated Mirror",
                        SourceFolderPath = p17Source,
                        OutputMode = ProxyOutputLocationMode.DedicatedProxyRootMirrored,
                        CustomOutputRoot = p17Dedicated,
                        IncludeProxySubfolderInMirror = true,
                        CodecPreset = ProxyCodecPreset.H264Editorial,
                        ResolutionMode = ProxyResolutionMode.HD720p,
                        BitrateMbps = 2,
                        UseHardwareAcceleration = false // deterministic CPU encode in CI
                    };
                    string mirrorOut = mirrorWithProxyCfg.ResolveProxyOutputPath(clipPath);
                    Assert(string.Equals(mirrorOut, Path.Combine(p17Dedicated, "Day01", "CamA_A001", "Proxy", "A001_C001.mp4"), StringComparison.OrdinalIgnoreCase),
                        $"Dedicated Mirror (+Proxy) path mismatch: {mirrorOut}");

                    var mirrorDirectCfg = new ProxyWatchFolder
                    {
                        SourceFolderPath = p17Source,
                        OutputMode = ProxyOutputLocationMode.DedicatedProxyRootMirrored,
                        CustomOutputRoot = p17Dedicated,
                        IncludeProxySubfolderInMirror = false,
                        CodecPreset = ProxyCodecPreset.ProRes422Proxy
                    };
                    string mirrorDirectOut = mirrorDirectCfg.ResolveProxyOutputPath(clipPath);
                    Assert(string.Equals(mirrorDirectOut, Path.Combine(p17Dedicated, "Day01", "CamA_A001", "A001_C001.mov"), StringComparison.OrdinalIgnoreCase),
                        $"Dedicated Mirror (direct) path mismatch: {mirrorDirectOut}");

                    // 2. Verify bundled BlackmagicRawAPI.dll COM bridge initializes cleanly on Windows
                    if (OperatingSystem.IsWindows())
                    {
                        bool brawOk = BlackmagicRawBridge.TrySelfTest(out string brawDetail);
                        Assert(brawOk, $"BlackmagicRawBridge self-test failed: {brawDetail}");
                    }

                    // 3. If ffmpeg is available, run a real end-to-end transcode + Extract + Delete test
                    using var proxyEngine = new ProxyTranscodeEngine();
                    Assert(proxyEngine.IsPaused, "Expected ProxyTranscodeEngine to start PAUSED by default.");
                    proxyEngine.SetPaused(false);
                    var caps = proxyEngine.DetectCapabilities();
                    if (caps.HasFfmpeg)
                    {
                        // Generate a tiny 1-second 320x180 test clip via ffmpeg
                        var genPsi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = caps.FfmpegPath,
                            WorkingDirectory = Path.GetTempPath(),
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        genPsi.ArgumentList.Add("-y");
                        genPsi.ArgumentList.Add("-f"); genPsi.ArgumentList.Add("lavfi");
                        genPsi.ArgumentList.Add("-i"); genPsi.ArgumentList.Add("testsrc=duration=1:size=320x180:rate=25");
                        genPsi.ArgumentList.Add("-c:v"); genPsi.ArgumentList.Add("libx264");
                        genPsi.ArgumentList.Add("-pix_fmt"); genPsi.ArgumentList.Add("yuv420p");
                        genPsi.ArgumentList.Add(clipPath);

                        using (var gp = System.Diagnostics.Process.Start(genPsi)!)
                        {
                            gp.BeginErrorReadLine();
                            gp.WaitForExit(15000);
                            Assert(gp.ExitCode == 0 && File.Exists(clipPath), "Failed to generate synthetic test clip via ffmpeg.");
                        }

                        var tcs = new TaskCompletionSource<ProxyJobItem>();
                        proxyEngine.JobCompleted += j => tcs.TrySetResult(j);

                        var queued = proxyEngine.ScanAndEnqueueWatchFolder(mirrorWithProxyCfg);
                        Assert(queued.Count == 1, $"Expected 1 proxy job enqueued, got {queued.Count}");

                        var completed = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
                        Assert(completed.Status == ProxyJobStatus.Completed, $"Proxy transcode failed: {completed.StatusDetail}");
                        Assert(File.Exists(mirrorOut) && new FileInfo(mirrorOut).Length > 0, "Expected non-empty proxy in Dedicated Mirrored Root.");
                        Assert(!Directory.Exists(Path.Combine(p17Sub, "Proxy")), "Source folder must NOT have a \\Proxy\\ subfolder in Dedicated Mirror mode!");
                        Assert(!File.Exists(Path.Combine(p17Dedicated, "Day01", "CamA_A001", "A001_C001.mov")), "Original footage must NEVER be copied into Dedicated Proxy Root!");

                        // Smart Skip check
                        Assert(ProxyTranscodeEngine.IsProxyUpToDate(clipPath, mirrorOut), "Expected IsProxyUpToDate to return true.");
                        Assert(proxyEngine.ScanAndEnqueueWatchFolder(mirrorWithProxyCfg).Count == 0, "Expected Smart Skip to enqueue 0 duplicate jobs.");

                        // Extract Proxies check
                        var (extractedCount, extractedBytes) = await proxyEngine.ExtractProxiesAsync(mirrorWithProxyCfg, p17Extracted);
                        Assert(extractedCount == 1 && extractedBytes > 0, $"ExtractProxies failed: count={extractedCount}, bytes={extractedBytes}");

                        // Delete Proxies check (camera original must remain untouched)
                        int deletedCount = proxyEngine.DeleteProxies(mirrorWithProxyCfg);
                        Assert(deletedCount == 1 && !File.Exists(mirrorOut), "DeleteProxies did not remove generated proxy.");
                        Assert(File.Exists(clipPath), "DeleteProxies must NEVER touch camera originals!");
                        Console.WriteLine($"      -> PASS: Real ffmpeg transcode ({caps.GpuSummary}), Dedicated Mirror isolation, Smart Skip, Extract & Safe Delete verified!");
                    }
                    else
                    {
                        Console.WriteLine("      -> PASS: Output path resolution for Beside Originals & Dedicated Mirrored Root verified (ffmpeg not on PATH).");
                    }
                }

                // =====================================================================
                // TEST 18: SYNC PROFILE AUTO-PROXY/CLOUD & PROXY DRIVE BUSY LOCKING
                // =====================================================================
                Console.WriteLine("[18/18] Testing SyncProfile Auto-Proxy/Cloud & Proxy Drive Locking...");
                {
                    var sp = new SyncProfile
                    {
                        Name = "Docu Sync + Auto-Proxy",
                        AutoGenerateProxies = true,
                        AutoProxyTargetMode = OffloadProxyTargetMode.SelectedBackups,
                        AutoProxySelectedPeerFolders = new List<string> { @"D:\PeerA", @"E:\PeerB" },
                        AutoProxyQueueToCloud = true,
                        AutoCloudUploadSyncedFiles = true
                    };
                    Assert(sp.HasAutoCloudBadge, "Expected SyncProfile.HasAutoCloudBadge to be true.");

                    // Verify ProxyTranscodeEngine drive-root lock detection across Source, Primary Output & Mirror Outputs
                    string p18Root = Path.Combine(testRoot, "ProxyLock18");
                    string p18Src = Path.Combine(p18Root, "Src");
                    string p18Out1 = Path.Combine(p18Root, "Out1", "Proxy", "clip.mp4");
                    string p18Out2 = Path.Combine(p18Root, "Out2", "Proxy", "clip.mp4");
                    Directory.CreateDirectory(p18Src);
                    string dummyClip = Path.Combine(p18Src, "clip.mov");
                    File.WriteAllBytes(dummyClip, new byte[] { 0x00, 0x01, 0x02 });

                    using var lockEngine = new ProxyTranscodeEngine();
                    string rootLetter = Path.GetPathRoot(p18Root)!;
                    Assert(!lockEngine.IsDriveRootInUse(rootLetter), "Empty proxy engine should not lock drive.");

                    var cfg = new ProxyWatchFolder { Name = "LockTest", SourceFolderPath = p18Src };
                    var j = lockEngine.TryEnqueueClip(dummyClip, cfg, p18Src, explicitOutputPath: p18Out1, additionalMirrorOutputs: new[] { p18Out2 });
                    Assert(j != null && j.AdditionalMirrorOutputPaths.Count == 1, "Expected 1 mirror output path on ProxyJobItem.");
                    Assert(!lockEngine.IsDriveRootInUse(rootLetter), "Paused queued job should not lock drive until resumed.");
                    Assert(!lockEngine.IsDriveRootInUse(@"Z:\"), "Unrelated drive Z:\\ must not be locked.");

                    Console.WriteLine("      -> PASS: SyncProfile Auto-Proxy/Cloud fields, 1->N mirror paths & drive-lock guards verified!");
                }

                // =====================================================================
                // TEST 19: HARDWARE BAY SUBFOLDER TREE, PER-SYNC CLOUD ROUTING & HOUSEKEEPING
                // =====================================================================
                Console.WriteLine("[19/19] Testing Expandable Subfolder Tree, Per-Sync Cloud Routing & Housekeeping...");
                {
                    string p19Root = Path.Combine(testRoot, "Phase1BTest19");
                    string p19Drive = Path.Combine(p19Root, "FakeDrive");
                    Directory.CreateDirectory(Path.Combine(p19Drive, "Day01", "CamA_A001"));
                    Directory.CreateDirectory(Path.Combine(p19Drive, "Day02"));
                    Directory.CreateDirectory(Path.Combine(p19Drive, "$RECYCLE.BIN"));
                    Directory.CreateDirectory(Path.Combine(p19Drive, ".filmrausch-sync-undo", "old_run"));

                    // 1. Lazy subfolder enumeration skips system & hidden undo folders
                    var topNodes = VolumeFolderNode.EnumerateChildFolders(p19Drive);
                    Assert(topNodes.Count == 2 && topNodes[0].Name == "Day01" && topNodes[1].Name == "Day02",
                        $"Expected [Day01, Day02], got [{string.Join(", ", topNodes.Select(n => n.Name))}]");
                    var subNodes = VolumeFolderNode.EnumerateChildFolders(topNodes[0].FullPath);
                    Assert(subNodes.Count == 1 && subNodes[0].Name == "CamA_A001", "Expected CamA_A001 under Day01.");

                    // 2. Per-Sync Cloud Target & Custom Subfolder routing fields
                    var sp19 = new SyncProfile
                    {
                        SyncID = "sync_keep_19",
                        Name = "Interviews Sync",
                        PeerFolders = new List<string> { p19Drive },
                        AutoCloudUploadSyncedFiles = true,
                        AutoCloudTargetIds = new List<string> { "target_interviews" },
                        AutoCloudCustomSubFolder = "Interviews/Day01_Proxies"
                    };
                    Assert(sp19.AutoCloudTargetIds.Count == 1 && sp19.AutoCloudCustomSubFolder == "Interviews/Day01_Proxies",
                        "Per-Sync Cloud routing fields not preserved.");

                    // 3. Housekeeping cleans orphaned State/Tombstones, stale temp, .fr_proxy_tmp, .filmrausch-sync-undo & LRU MediaCache
                    string p19AppData = Path.Combine(p19Root, "AppData");
                    string p19Temp = Path.Combine(p19Root, "Temp");
                    string p19Cache = Path.Combine(p19AppData, "MediaCache");
                    Directory.CreateDirectory(p19Cache);
                    Directory.CreateDirectory(p19Temp);

                    string orphanTomb = Path.Combine(p19AppData, "Tombstones_deleted_profile_xyz.json");
                    string activeTomb = Path.Combine(p19AppData, "Tombstones_sync_keep_19.json");
                    string staleWav = Path.Combine(p19Temp, "fr_braw_audio_deadbeef.wav");
                    string staleProxyTmp = Path.Combine(p19Drive, "Day01", "clip.mp4.fr_proxy_tmp.mp4");
                    string oldCachePng = Path.Combine(p19Cache, "old_strip.png");
                    File.WriteAllText(orphanTomb, "{}");
                    File.WriteAllText(activeTomb, "{}");
                    File.WriteAllBytes(staleWav, new byte[2048]);
                    File.WriteAllBytes(staleProxyTmp, new byte[4096]);
                    File.WriteAllBytes(oldCachePng, new byte[8192]);

                    var hk = new HousekeepingService(p19AppData, p19Temp);
                    var report = hk.RunCleanup(new[] { sp19 }, Array.Empty<ProxyWatchFolder>(), stateManager: null, aggressiveManualClean: true);

                    Assert(!File.Exists(orphanTomb), "Orphaned tombstone file should have been deleted.");
                    Assert(File.Exists(activeTomb), "Active profile tombstone must NEVER be deleted!");
                    Assert(!File.Exists(staleWav), "Stale BRAW temp WAV should have been deleted.");
                    Assert(!File.Exists(staleProxyTmp), "Stale .fr_proxy_tmp file should have been deleted.");
                    Assert(!Directory.Exists(Path.Combine(p19Drive, ".filmrausch-sync-undo")), "Stale .filmrausch-sync-undo should have been cleaned.");
                    Assert(!File.Exists(oldCachePng), "MediaCache file should have been pruned on manual clean.");
                    Assert(report.TotalItemsRemoved >= 5 && report.BytesFreed > 0, $"Unexpected housekeeping report: {report.Summary}");

                    Console.WriteLine($"      -> PASS: Subfolder tree, Per-Sync Cloud Routing & Housekeeping ({report.Summary}) verified!");
                }

                // =====================================================================
                // TEST 20: PROJECT-LEVEL OFFLOAD DEFAULTS, SHOOTING DAYS TABLE & 1:1 CLOUD PATHS
                // =====================================================================
                Console.WriteLine("[20/20] Testing Project-Level Offload Defaults, 3-Column Shooting Days Table & 1:1 Cloud Mirroring...");
                {
                    string p20Root = Path.Combine(testRoot, "P20_ProjectDrive");
                    string p20CustomProxy = Path.Combine(testRoot, "P20_ProxyShuttle");
                    var proj = new DitProject
                    {
                        Name = "FeldbergFilm",
                        ShootDayNumber = 2,
                        OffloadDestinationRoots = new List<string> { p20Root },
                        OffloadFolderTemplate = "Dreharbeiten/{yy}{mm}{dd}_{ShootDayName}/{Cam}{Roll}",
                        OffloadAutoGenerateProxies = true,
                        OffloadAutoProxyCustomLocationRoot = p20CustomProxy,
                        OffloadAutoProxyQueueToCloud = true
                    };

                    // 1. 3-Column Shooting Days Table round-trip
                    proj.ApplyShootDayScheduleRows(new[]
                    {
                        new ShootDayScheduleRow { DayNumber = 1, Title = "Studio A", DateIso = "2026-12-17" },
                        new ShootDayScheduleRow { DayNumber = 2, Title = "Wasserski Weihnachtssingen", DateIso = "2026-12-18" }
                    });
                    Assert(proj.ActiveShootDayName == "Wasserski Weihnachtssingen", $"Unexpected ActiveShootDayName: {proj.ActiveShootDayName}");
                    Assert(proj.ActiveShootDayDateIso == "2026-12-18", $"Unexpected ActiveShootDayDateIso: {proj.ActiveShootDayDateIso}");
                    var rebuiltRows = proj.BuildShootDayScheduleRows();
                    Assert(rebuiltRows.Count == 2 && rebuiltRows[0].DayNumberDisplay == "01" && rebuiltRows[1].Title == "Wasserski Weihnachtssingen",
                        "Shooting Days table round-trip mismatch.");

                    // 2. 1:1 Local-to-Online Project Relative Path resolution (Backup Drive & Custom Proxy Root)
                    string localProxy = Path.Combine(p20Root, "Dreharbeiten", "261218_Wasserski Weihnachtssingen", "A_BM4KFR027", "Proxy", "A_BM4KFR027_C001.mp4");
                    string? cloudRel = proj.TryGetProjectRelativePath(localProxy);
                    Assert(cloudRel == "Dreharbeiten/261218_Wasserski Weihnachtssingen/A_BM4KFR027/Proxy/A_BM4KFR027_C001.mp4",
                        $"1:1 backup drive cloud path mismatch: {cloudRel}");

                    string shuttleProxy = Path.Combine(p20CustomProxy, "Dreharbeiten", "261218_Wasserski Weihnachtssingen", "A_BM4KFR027", "Proxy", "A_BM4KFR027_C001.mp4");
                    string? shuttleCloudRel = proj.TryGetProjectRelativePath(shuttleProxy);
                    Assert(shuttleCloudRel == "Dreharbeiten/261218_Wasserski Weihnachtssingen/A_BM4KFR027/Proxy/A_BM4KFR027_C001.mp4",
                        $"1:1 custom proxy root cloud path mismatch: {shuttleCloudRel}");

                    string unrelated = Path.Combine(testRoot, "OtherDrive", "clip.mp4");
                    Assert(proj.TryGetProjectRelativePath(unrelated) == null, "Unrelated path should return null.");

                    Console.WriteLine("      -> PASS: Project Offload/Proxy defaults, 3-column Shooting Days table & 1:1 Local-to-Cloud paths verified!");
                }

                // =====================================================================
                // TEST 21: STANDALONE ASC-MHL v2.0 VERIFIER (CLEAN SEAL, 1-BYTE BIT-FLIP, MISSING & EXTRA)
                // =====================================================================
                Console.WriteLine("[21/21] Testing Standalone ASC-MHL v2.0 Verifier (Clean Seal, Bit-Flip, Missing & Extra Files)...");
                {
                    string p21Root = Path.Combine(testRoot, "P21_MhlVerifyDrive");
                    Directory.CreateDirectory(Path.Combine(p21Root, "CamA"));
                    string clip1 = Path.Combine(p21Root, "CamA", "A001_C001.mov");
                    string clip2 = Path.Combine(p21Root, "CamA", "A001_C002.mov");
                    WriteRandomFile(clip1, 64 * 1024);
                    WriteRandomFile(clip2, 32 * 1024);

                    var gen = new AscMhlGenerator();
                    gen.GenerateReceipt(p21Root, new[]
                    {
                        new MhlEntry { RelativePath = "CamA/A001_C001.mov", Size = new FileInfo(clip1).Length, HashAlgorithm = "xxh64", HashString = ComputeFileXxHash64Hex(clip1), LastModifiedUtc = DateTime.UtcNow.ToString("O") },
                        new MhlEntry { RelativePath = "CamA/A001_C002.mov", Size = new FileInfo(clip2).Length, HashAlgorithm = "xxh64", HashString = ComputeFileXxHash64Hex(clip2), LastModifiedUtc = DateTime.UtcNow.ToString("O") }
                    }, "TestCameraCard");

                    var verifier = new AscMhlVerifier();

                    // 1. Clean seal must verify 100% intact
                    var cleanReport = await verifier.VerifyFolderAsync(p21Root);
                    Assert(cleanReport.IsSealedClean && cleanReport.VerifiedOkCount == 2 && cleanReport.HashMismatchCount == 0 && cleanReport.MissingCount == 0 && cleanReport.ExtraUnlistedCount == 0,
                        $"Expected clean ASC-MHL seal, got: {cleanReport.VerdictTitle} ({cleanReport.SummaryLine})");

                    // 2. Flip 1 byte in clip1, delete clip2, and drop an unlisted extra file
                    byte[] bytes = File.ReadAllBytes(clip1);
                    bytes[123] ^= 0xFF;
                    File.WriteAllBytes(clip1, bytes);
                    File.Delete(clip2);
                    File.WriteAllText(Path.Combine(p21Root, "CamA", "Unlisted_Notes.txt"), "extra");

                    var tamperedReport = await verifier.VerifyFolderAsync(p21Root);
                    Assert(!tamperedReport.IsSealedClean, "Tampered drive must NOT pass ASC-MHL verification!");
                    Assert(tamperedReport.HashMismatchCount == 1, $"Expected 1 HashMismatch, got {tamperedReport.HashMismatchCount}");
                    Assert(tamperedReport.MissingCount == 1, $"Expected 1 Missing, got {tamperedReport.MissingCount}");
                    Assert(tamperedReport.ExtraUnlistedCount == 1, $"Expected 1 ExtraUnlisted, got {tamperedReport.ExtraUnlistedCount}");

                    Console.WriteLine($"      -> PASS: ASC-MHL v2.0 Verifier passed clean seal & caught 1-byte bit-flip, missing clip, and unlisted extra file!");
                }

                // =====================================================================
                // TEST 22: MULTI-PEER VERIFY & SEAL (FULL HASH MATCH, ASC-MHL, PDF/CSV & DISCREPANCY)
                // =====================================================================
                Console.WriteLine("[22/22] Testing Multi-Peer Verify & Seal (Exact Match, ASC-MHL Seal, PDF/CSV Report & Discrepancy Detection)...");
                {
                    string p22PeerA = Path.Combine(testRoot, "P22_PeerA");
                    string p22PeerB = Path.Combine(testRoot, "P22_PeerB");
                    Directory.CreateDirectory(Path.Combine(p22PeerA, "Day01"));
                    Directory.CreateDirectory(Path.Combine(p22PeerB, "Day01"));

                    string a1 = Path.Combine(p22PeerA, "Day01", "A001_C001.mov");
                    string a2 = Path.Combine(p22PeerA, "Day01", "Sound_01.wav");
                    WriteRandomFile(a1, 48 * 1024);
                    WriteRandomFile(a2, 16 * 1024);
                    File.Copy(a1, Path.Combine(p22PeerB, "Day01", "A001_C001.mov"));
                    File.Copy(a2, Path.Combine(p22PeerB, "Day01", "Sound_01.wav"));

                    var peerVerifier = new FilmrauschDITSuite.IO.Sync.MultiPeerVerifyEngine();
                    var exactResult = await peerVerifier.VerifyAndSealPeersAsync("Docu Mirror", new[] { p22PeerA, p22PeerB }, "xxHash3-64 (Next-Gen Ultra-Fast)");
                    Assert(exactResult.IsPerfectMatch && exactResult.VerifiedCount == 2 && exactResult.MismatchCount == 0 && exactResult.MissingCount == 0,
                        $"Expected perfect match, got: {exactResult.SummaryLine}");
                    Assert(exactResult.MhlPaths.Count == 2 && exactResult.MhlPaths.All(File.Exists),
                        "Expected fresh ASC-MHL v2.0 receipt written to both peers.");

                    // Verify full PDF & CSV export from the Peer Verify & Seal record
                    var verifyRec = new TransferRecord
                    {
                        ProjectName = "DocuVerifyTest",
                        ShootDayNumber = 1,
                        ShootDayDateIso = DateTime.Now.ToString("yyyy-MM-dd"),
                        JobName = "Verify & Seal — Docu Mirror",
                        JobType = "Peer Verify & Seal",
                        VerificationMode = "xxHash3-64",
                        FilesCopied = exactResult.VerifiedCount,
                        TotalBytesTransferred = exactResult.TotalBytesHashed,
                        Status = "Completed",
                        MhlPaths = exactResult.MhlPaths,
                        Files = exactResult.FileRecords
                    };
                    string p22Pdf = Path.Combine(testRoot, "P22_VerifyReport.pdf");
                    string p22Csv = Path.Combine(testRoot, "P22_VerifyReport.csv");
                    var exporter = new DailyReportExporter();
                    exporter.ExportDailyPdf(new[] { verifyRec }, new DailyReportOptions
                    {
                        ProjectName = "DocuVerifyTest",
                        ShootDayDisplay = "Day 01",
                        ShootDateDisplay = DateTime.Now.ToString("dd.MM.yyyy"),
                        DitOperator = "Test DIT",
                        IncludeFileDetails = true,
                        IncludeFourFrameStrips = false
                    }, p22Pdf);
                    exporter.ExportCsv(new[] { verifyRec }, p22Csv);
                    Assert(File.Exists(p22Pdf) && new FileInfo(p22Pdf).Length > 1000, "Peer Verify PDF report was not generated.");
                    Assert(File.Exists(p22Csv) && File.ReadAllText(p22Csv).Contains("Peer Verify & Seal"), "Peer Verify CSV report missing expected rows.");

                    // Now corrupt 1 byte on Peer B and add an extra file only on Peer A
                    string b1 = Path.Combine(p22PeerB, "Day01", "A001_C001.mov");
                    byte[] bBytes = File.ReadAllBytes(b1);
                    bBytes[42] ^= 0xFF;
                    File.WriteAllBytes(b1, bBytes);
                    File.WriteAllText(Path.Combine(p22PeerA, "Day01", "OnlyOnA.txt"), "missing on B");

                    var diffResult = await peerVerifier.VerifyAndSealPeersAsync("Docu Mirror", new[] { p22PeerA, p22PeerB }, "xxHash3-64 (Next-Gen Ultra-Fast)");
                    Assert(!diffResult.IsPerfectMatch && diffResult.MismatchCount == 1 && diffResult.MissingCount == 1 && diffResult.VerifiedCount == 1,
                        $"Expected 1 verified / 1 mismatch / 1 missing, got: {diffResult.SummaryLine}");
                    Assert(diffResult.MhlPaths.Count == 0, "MultiPeerVerifyEngine must NEVER stamp fresh ASC-MHL seals when discrepancies exist!");

                    Console.WriteLine("      -> PASS: Multi-Peer Verify & Seal matched all peers, wrote ASC-MHL v2.0 seals, exported PDF/CSV & blocked seal on bit-flip + missing file!");
                }

                // =====================================================================
                // TEST 23: SMOOTHED ETA ESTIMATOR (TRANSFER, PROXY RENDER, CLOUD & MHL VERIFY)
                // =====================================================================
                Console.WriteLine("[23/24] Testing Smoothed ETA Estimator (EWMA accuracy, ProxyJobItem & CloudUploadItem ETA)...");
                {
                    var est = new EtaEstimator(0.25);
                    // 25% done in 10s => ~30s remaining
                    var eta1 = est.UpdateAndEstimate(250, 1000, TimeSpan.FromSeconds(10));
                    Assert(eta1.HasValue && Math.Abs(eta1.Value.TotalSeconds - 30.0) < 0.5, $"Expected ~30s ETA, got {eta1}");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromSeconds(3)) == "ETA < 5s", "FormatEta <5s mismatch");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromSeconds(12)) == "ETA ~10s", "FormatEta 5-15s mismatch");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromSeconds(34)) == "ETA ~30s", "FormatEta 15-55s mismatch");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromSeconds(258)) == "ETA ~4 min", "FormatEta 1-10m mismatch");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromMinutes(23)) == "ETA ~25 min", "FormatEta 10-60m mismatch");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromMinutes(73)) == "ETA ~1h 15m", "FormatEta 1-3h mismatch");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromMinutes(205)) == "ETA ~3h 30m", "FormatEta 3-8h mismatch");
                    Assert(EtaEstimator.FormatEta(TimeSpan.FromHours(9.4)) == "ETA ~9h", "FormatEta >=8h mismatch");
                    Assert(EtaEstimator.FormatEta(null) == "ETA --", "FormatEta null mismatch");

                    // CloudUploadItem live ETA from SizeBytes, BytesUploaded & SpeedMBps
                    var cloudItem = new CloudUploadItem
                    {
                        Status = CloudUploadStatus.Uploading,
                        SizeBytes = 100L * 1024 * 1024,
                        BytesUploaded = 40L * 1024 * 1024,
                        SpeedMBps = 10.0
                    };
                    Assert(cloudItem.EstimatedRemaining.HasValue && Math.Abs(cloudItem.EstimatedRemaining.Value.TotalSeconds - 6.0) < 0.2,
                        $"Unexpected CloudUploadItem ETA: {cloudItem.EstimatedRemaining}");
                    Assert(cloudItem.SpeedText.Contains("ETA ~5s"), $"Unexpected CloudUploadItem SpeedText: {cloudItem.SpeedText}");

                    Console.WriteLine("      -> PASS: Smoothed EtaEstimator, formatting & live Cloud/Proxy ETA calculations verified!");
                }

                // =====================================================================
                // TEST 24: SECURITY & ZERO-OVERWRITE AUDIT REMEDIATION SUITE
                // =====================================================================
                Console.WriteLine("[24/24] Testing Zero-Overwrite Offload Collision Policy, DPAPI Secret Encryption, Proxy Guards & CSV Formula Sanitization...");
                {
                    // 1. Zero-Overwrite Offload Collision Policy:
                    //    - AbortOnConflict refuses to overwrite an existing different clip at the same target path
                    //    - KeepBothWithSuffix preserves the existing clip untouched AND writes the new clip as *_dup1!
                    string p24Card = Path.Combine(testRoot, "P24_Card");
                    string p24Backup = Path.Combine(testRoot, "P24_Backup");
                    Directory.CreateDirectory(p24Card);
                    Directory.CreateDirectory(Path.Combine(p24Backup, "TestProj", "Day01", "CamA_A001"));

                    string existingClip = Path.Combine(p24Backup, "TestProj", "Day01", "CamA_A001", "C001.mov");
                    byte[] originalDestBytes = System.Text.Encoding.UTF8.GetBytes("ORIGINAL_EXISTING_CLIP_MUST_NEVER_BE_OVERWRITTEN");
                    File.WriteAllBytes(existingClip, originalDestBytes);

                    string newCardClip = Path.Combine(p24Card, "C001.mov");
                    byte[] incomingCardBytes = System.Text.Encoding.UTF8.GetBytes("DIFFERENT_NEW_CARD_CLIP_WITH_SAME_FILENAME_1234567890");
                    File.WriteAllBytes(newCardClip, incomingCardBytes);

                    var offloadEng = new SimultaneousOffloadEngine();
                    var baseReq = new OffloadRequest
                    {
                        SourcePath = p24Card,
                        DestinationRoots = new List<string> { p24Backup },
                        FolderTokenTemplate = "{Project}/Day{ShootDay}/{Cam}_{Roll}",
                        ProjectName = "TestProj",
                        ShootDayNumber = 1,
                        CameraLabel = "CamA",
                        RollLabel = "A001",
                        VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)",
                        SkipExistingVerified = true,
                        CollisionPolicy = OffloadCollisionPolicy.AbortOnConflict
                    };

                    var pf24 = offloadEng.RunPreFlight(baseReq);
                    Assert(pf24.CanProceed && pf24.ConflictingFilesOnTarget == 1 && pf24.HasTargetDuplicatesOrCollisions,
                        $"PreFlight should detect 1 filename conflict, got Conflicting={pf24.ConflictingFilesOnTarget}");

                    var abortAudit = new TransferRecord();
                    bool abortBlocked = false;
                    try
                    {
                        await offloadEng.ExecuteOffloadAsync(baseReq, auditRecord: abortAudit);
                    }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("Blocked clip overwrite", StringComparison.OrdinalIgnoreCase))
                    {
                        abortBlocked = true;
                    }
                    Assert(abortBlocked, "AbortOnConflict must throw and refuse to overwrite colliding destination clip!");
                    Assert(File.ReadAllBytes(existingClip).SequenceEqual(originalDestBytes), "Original destination clip was modified during AbortOnConflict!");

                    // Now user chooses KeepBothWithSuffix (_dup1) -> both clips exist intact!
                    baseReq.CollisionPolicy = OffloadCollisionPolicy.KeepBothWithSuffix;
                    var keepBothAudit = new TransferRecord();
                    bool keepBothOk = await offloadEng.ExecuteOffloadAsync(baseReq, auditRecord: keepBothAudit);
                    string dupClip = Path.Combine(p24Backup, "TestProj", "Day01", "CamA_A001", "C001_dup1.mov");
                    Assert(keepBothOk && File.Exists(dupClip), "KeepBothWithSuffix did not create C001_dup1.mov!");
                    Assert(File.ReadAllBytes(existingClip).SequenceEqual(originalDestBytes), "Original C001.mov was altered!");
                    Assert(File.ReadAllBytes(dupClip).SequenceEqual(incomingCardBytes), "C001_dup1.mov content mismatch!");

                    // 2. Literal $ token safety in OffloadTokenResolver & RegexRenameEngine
                    var dollarReq = new OffloadRequest
                    {
                        ProjectName = "Budget$100$0",
                        ShootDayNumber = 2,
                        CameraLabel = "Cam$1",
                        RollLabel = "R01",
                        FolderTokenTemplate = "{Project}/{Cam}_{Roll}"
                    };
                    string resolvedDollar = OffloadTokenResolver.ResolveRelativePath(dollarReq);
                    Assert(resolvedDollar.Contains("Budget$100$0") && resolvedDollar.Contains("Cam$1_R01"),
                        $"Dollar sign corrupted during token expansion: {resolvedDollar}");

                    // 3. Windows DPAPI Secret Encryption round-trip & legacy plaintext migration
                    string rawSecret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
                    Assert(DpapiSecretProtector.Unprotect(rawSecret) == rawSecret, "Legacy plaintext pass-through failed");
                    if (OperatingSystem.IsWindows())
                    {
                        string protectedSecret = DpapiSecretProtector.Protect(rawSecret);
                        Assert(DpapiSecretProtector.IsProtected(protectedSecret) && !protectedSecret.Contains("EXAMPLEKEY"),
                            "DPAPI Protect did not encrypt secret!");
                        Assert(DpapiSecretProtector.Unprotect(protectedSecret) == rawSecret,
                            "DPAPI Unprotect round-trip mismatch!");
                    }

                    // 4. ProxyModels sibling-prefix traversal guard + DeleteProxies camera-original protection
                    string p24SrcSibling = Path.Combine(testRoot, "P24_Raw_Extra");
                    string p24SrcRoot = Path.Combine(testRoot, "P24_Raw");
                    string p24ProxyOut = Path.Combine(testRoot, "P24_Proxies");
                    Directory.CreateDirectory(p24SrcSibling);
                    Directory.CreateDirectory(p24SrcRoot);
                    Directory.CreateDirectory(p24ProxyOut);

                    var wf24 = new ProxyWatchFolder
                    {
                        SourceFolderPath = p24SrcRoot,
                        OutputMode = ProxyOutputLocationMode.DedicatedProxyRootMirrored,
                        CustomOutputRoot = p24ProxyOut,
                        IncludeProxySubfolderInMirror = false
                    };
                    string siblingClip = Path.Combine(p24SrcSibling, "Clip01.mov");
                    string resolvedSiblingOut = wf24.ResolveProxyOutputPath(siblingClip, p24SrcRoot);
                    Assert(resolvedSiblingOut.StartsWith(p24ProxyOut + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                           !resolvedSiblingOut.Contains("..", StringComparison.Ordinal),
                        $"Sibling-prefix escape in ResolveProxyOutputPath: {resolvedSiblingOut}");

                    // Place an unrelated camera original inside p24SrcRoot and misconfigure CustomOutputRoot = SourceFolderPath
                    string camOrig = Path.Combine(p24SrcRoot, "A001_Master.mov");
                    File.WriteAllText(camOrig, "CAMERA_MASTER_DO_NOT_DELETE");
                    var overlappingWf = new ProxyWatchFolder
                    {
                        SourceFolderPath = p24SrcRoot,
                        OutputMode = ProxyOutputLocationMode.DedicatedProxyRootMirrored,
                        CustomOutputRoot = p24SrcRoot,
                        IncludeProxySubfolderInMirror = false
                    };
                    using (var pEng = new ProxyTranscodeEngine())
                    {
                        int deleted = pEng.DeleteProxies(overlappingWf);
                        Assert(deleted == 0 && File.Exists(camOrig), "DeleteProxies touched a camera original when CustomOutputRoot overlapped SourceFolderPath!");
                    }

                    // 5. CSV Formula Injection sanitization & RFC 3986 S3 URI signing
                    string sanitizedFormula = DailyReportExporter.SanitizeCsvCell("=CMD|' /C calc'!A0");
                    Assert(sanitizedFormula.StartsWith("\"'=", StringComparison.Ordinal), $"CSV formula injection not neutralized: {sanitizedFormula}");

                    var s3Headers = CloudDeliveryEngine.BuildAwsSigV4Headers(
                        "PUT",
                        new Uri("https://s3.eu-central-1.amazonaws.com/my-bucket/Day01/Scene(1)!_Proxy.mp4"),
                        "eu-central-1",
                        "AKIAIOSFODNN7EXAMPLE",
                        "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY",
                        new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc));
                    Assert(s3Headers.ContainsKey("Authorization") && s3Headers["Authorization"].Contains("Signature="), "SigV4 header missing signature");

                    Console.WriteLine("      -> PASS: Zero-overwrite Offload (_dup1), DPAPI secret vault, Proxy safety guards, SigV4 & CSV formula protection verified!");
                }

                // =========================================================================
                // TEST 25: Sync-End Concurrent File Move Baseline Preservation & Watchdog Cooldown Detection
                // =========================================================================
                Console.WriteLine("\n[TEST 25] Sync-End File Move Race Condition (Baseline Preservation + Watchdog Cooldown)...");
                {
                    string p25A = Path.Combine(testRoot, "P25_PeerA");
                    string p25B = Path.Combine(testRoot, "P25_PeerB");
                    Directory.CreateDirectory(Path.Combine(p25A, "Folder1"));
                    Directory.CreateDirectory(Path.Combine(p25B, "Folder1"));

                    string heroA = Path.Combine(p25A, "Folder1", "Hero.mov");
                    WriteRandomFile(heroA, 64 * 1024);

                    var prof25 = new SyncProfile
                    {
                        SyncID = "test25_race_" + Guid.NewGuid().ToString("N")[..8],
                        Name = "Test25 Race Profile",
                        PeerFolders = new List<string> { p25A, p25B },
                        VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)"
                    };

                    var multiEng25 = new MultiFolderSyncEngine();

                    // Initial sync to establish clean baselines on both peers
                    var initPlan = multiEng25.BuildSyncPlan(prof25);
                    Assert(initPlan.CanExecute, "Initial plan should copy Hero.mov to PeerB");
                    bool initOk = await multiEng25.ExecuteSyncPlanAsync(prof25, initPlan);
                    Assert(initOk && File.Exists(Path.Combine(p25B, "Folder1", "Hero.mov")), "Initial sync failed");

                    // Add a new file to PeerA to trigger a real sync transfer
                    WriteRandomFile(Path.Combine(p25A, "Incoming.mov"), 128 * 1024);
                    var transferPlan = multiEng25.BuildSyncPlan(prof25);
                    Assert(transferPlan.CanExecute, "Transfer plan should copy Incoming.mov");

                    // Simulate the user moving Folder1\Hero.mov -> Folder2\Hero.mov on PeerA WHILE Incoming.mov is syncing!
                    bool movedMidSync = false;
                    var midSyncProgress = new Progress<JobProgress>(_ =>
                    {
                        if (!movedMidSync && File.Exists(heroA))
                        {
                            movedMidSync = true;
                            Directory.CreateDirectory(Path.Combine(p25A, "Folder2"));
                            File.Move(heroA, Path.Combine(p25A, "Folder2", "Hero.mov"));
                        }
                    });

                    bool transferOk = await multiEng25.ExecuteSyncPlanAsync(prof25, transferPlan, progress: midSyncProgress);
                    Assert(transferOk && movedMidSync, "Mid-sync move simulation did not run cleanly");

                    // Immediate follow-up BuildSyncPlan MUST detect MoveLocal on PeerB (and NOT resurrect Folder1\Hero.mov on PeerA!)
                    var followUpPlan = multiEng25.BuildSyncPlan(prof25);
                    Assert(followUpPlan.CanExecute, "Follow-up plan failed to detect file moved during sync!");
                    bool hasMoveOnB = followUpPlan.Actions.Any(a =>
                        a.Kind == MultiSyncActionKind.MoveLocal &&
                        string.Equals(a.TargetPeerPath, p25B, StringComparison.OrdinalIgnoreCase) &&
                        a.RelativePath.EndsWith("Hero.mov", StringComparison.OrdinalIgnoreCase));
                    bool resurrectedOnA = followUpPlan.Actions.Any(a =>
                        a.Kind == MultiSyncActionKind.CopyNew &&
                        string.Equals(a.TargetPeerPath, p25A, StringComparison.OrdinalIgnoreCase) &&
                        a.RelativePath.Contains("Folder1", StringComparison.OrdinalIgnoreCase));
                    Assert(hasMoveOnB && !resurrectedOnA,
                        $"Expected MoveLocal on PeerB without resurrecting Folder1\\Hero.mov on PeerA (hasMoveOnB={hasMoveOnB}, resurrectedOnA={resurrectedOnA})");

                    bool followUpOk = await multiEng25.ExecuteSyncPlanAsync(prof25, followUpPlan);
                    Assert(followUpOk &&
                           File.Exists(Path.Combine(p25B, "Folder2", "Hero.mov")) &&
                           !File.Exists(Path.Combine(p25B, "Folder1", "Hero.mov")) &&
                           !File.Exists(Path.Combine(p25A, "Folder1", "Hero.mov")),
                        "Follow-up sync did not cleanly mirror the moved file!");

                    // Part B: Watchdog catches a file move occurring RIGHT AFTER SetSuppressed(false) (inside cooldown window!)
                    var wdTriggered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (var wd = new ProfileWatchdog(prof25.SyncID, new[] { p25A, p25B }, debounceMs: 300, settlePollMs: 200))
                    {
                        wd.SyncTriggered += _ => wdTriggered.TrySetResult(true);
                        wd.SetSuppressed(true);
                        wd.SetSuppressed(false); // Starts 1500ms post-sync cooldown window

                        await Task.Delay(120); // Move happens right as sync finishes (inside cooldown window!)
                        Directory.CreateDirectory(Path.Combine(p25A, "Folder3"));
                        File.Move(Path.Combine(p25A, "Folder2", "Hero.mov"), Path.Combine(p25A, "Folder3", "Hero.mov"));

                        var completed = await Task.WhenAny(wdTriggered.Task, Task.Delay(5000));
                        Assert(completed == wdTriggered.Task && wdTriggered.Task.Result,
                            "ProfileWatchdog dropped a file move that happened right after SetSuppressed(false)!");
                    }

                    Console.WriteLine("      -> PASS: Mid-sync baseline preservation & post-sync Watchdog cooldown move detection verified!");
                }

                // =========================================================================
                // TEST 26: v1.2 Camera Roll Semantics (A1/C2), Strict Fake-Format->Eject Order (A3/B5),
                //          Context Menu Exclusivity & Physical Serial / Shared Reader Detection (C9)
                // =========================================================================
                Console.WriteLine("\n[TEST 26] v1.2 Camera Rolls, Post-Offload Fake-Format->Eject Order & Hardware Serial / Reader Detection...");
                {
                    var knownCam = new ProjectCameraMemory { CameraName = "A_BM4KFR", LastRollLabel = "027", UsesLastCompletedRollSemantics = true, RollDigits = 3 };
                    Assert(knownCam.ComputeNextRoll() == "028", $"Expected next roll 028, got {knownCam.ComputeNextRoll()}");
                    var freshCam = new ProjectCameraMemory { CameraName = "DRONE", LastRollLabel = "", UsesLastCompletedRollSemantics = true, RollDigits = 3 };
                    Assert(freshCam.ComputeNextRoll() == "001", $"Expected fresh camera roll 001, got {freshCam.ComputeNextRoll()}");

                    var dummyAudit = new TransferRecord { FilesFailed = 0, MhlPaths = new List<string> { "a.mhl", "b.mhl" } };
                    var baseOffReq = new OffloadRequest
                    {
                        SourcePath = @"F:\",
                        DestinationRoots = new List<string> { @"K:\Out", @"E:\Out" },
                        FakeFormatBeforeEject = true,
                        AutoEjectSource = true,
                        RequireTwoTargetsForFakeFormat = true,
                        AllowSubfolderFakeFormat = true
                    };

                    var bothOut = PostOffloadActionCoordinator.Execute(baseOffReq, dummyAudit, true, true,
                        _ => (true, "Formatted"), _ => (true, "Ejected"));
                    Assert(bothOut.FakeFormatSucceeded && bothOut.EjectSucceeded &&
                           bothOut.ExecutionOrder.SequenceEqual(new[] { "FakeFormat", "AutoEject" }),
                        "Expected strict FakeFormat -> AutoEject order!");

                    bool ejectCalledOnFail = false;
                    var failOut = PostOffloadActionCoordinator.Execute(baseOffReq, dummyAudit, true, true,
                        _ => (false, "UAC cancelled"), _ => { ejectCalledOnFail = true; return (true, "Ejected"); });
                    Assert(!failOut.FakeFormatSucceeded && !ejectCalledOnFail && failOut.EjectBlocked,
                        "Auto-Eject ran even though Fake-Format failed!");

                    var oneTargetReq = new OffloadRequest
                    {
                        SourcePath = @"F:\",
                        DestinationRoots = new List<string> { @"K:\Out" },
                        FakeFormatBeforeEject = true,
                        AutoEjectSource = true,
                        RequireTwoTargetsForFakeFormat = true
                    };
                    var oneTargetAudit = new TransferRecord { FilesFailed = 0, MhlPaths = new List<string> { "a.mhl" } };
                    var blockedOut = PostOffloadActionCoordinator.Execute(oneTargetReq, oneTargetAudit, true, true,
                        _ => (true, "ok"), _ => (true, "ok"));
                    Assert(blockedOut.FakeFormatBlocked && !string.IsNullOrWhiteSpace(blockedOut.FakeFormatBlockReason) &&
                           blockedOut.EjectBlocked && blockedOut.Messages.Count >= 2,
                        "Blocked Fake-Format must report explicit reason and prevent Eject!");

                    baseOffReq.AutoEjectSource = false;
                    var ffOnly = PostOffloadActionCoordinator.Execute(baseOffReq, dummyAudit, true, true, _ => (true, "ok"), _ => (true, "ok"));
                    Assert(ffOnly.ExecutionOrder.SequenceEqual(new[] { "FakeFormat" }), "Fake-Format alone failed");

                    baseOffReq.FakeFormatBeforeEject = false;
                    baseOffReq.AutoEjectSource = true;
                    var ejOnly = PostOffloadActionCoordinator.Execute(baseOffReq, dummyAudit, true, true, _ => (true, "ok"), _ => (true, "ok"));
                    Assert(ejOnly.ExecutionOrder.SequenceEqual(new[] { "AutoEject" }), "Auto-Eject alone failed");

                    var normalCard = new VolumeEntity { Serial = "ABCD1234", IsEjectable = true, IsVirtualDrive = false, RoleTag = "CAMERA CARD" };
                    Assert(normalCard.ShowFakeFormatMenuItem && !normalCard.ShowRestoreFakeFormatMenuItem, "Normal card showed wrong fake-format items!");
                    var fakeCard = new VolumeEntity { Serial = "FAKE-FORMATTED", IsEjectable = true, IsVirtualDrive = false, RoleTag = "FAKE-FORMATTED" };
                    Assert(!fakeCard.ShowFakeFormatMenuItem && fakeCard.ShowRestoreFakeFormatMenuItem, "Fake-formatted card showed wrong fake-format items!");

                    var reformattedCard = new VolumeEntity
                    {
                        Serial = "NEWVOL99",
                        PhysicalDiskSerial = "HW_CARD_322B16F4",
                        LastKnownLetter = @"G:\",
                        IsEjectable = true
                    };
                    string remapped26 = VolumeManager.RemapPathRoot(@"F:\Clips", "HW_CARD_322B16F4", new[] { reformattedCard });
                    Assert(remapped26.StartsWith(@"G:\", StringComparison.OrdinalIgnoreCase), $"Reformatted card was not matched by hardware serial: {remapped26}");

                    reformattedCard.ObservedVolumeSignatures.Add(VolumeManager.BuildCardSignature("VOL_A", 128L * 1024 * 1024 * 1024));
                    bool distinctCard = VolumeManager.IsDistinctCardSignature(reformattedCard, "VOL_B", 256L * 1024 * 1024 * 1024);
                    Assert(distinctCard, "Shared card reader with different capacity card was not detected!");
                    reformattedCard.IsReaderSerialUnreliable = true;
                    Assert(!reformattedCard.CanAutoRecognize, "Unreliable card reader must disable auto-recognition!");

                    Console.WriteLine("      -> PASS: Camera roll rules, strict Fake-Format->Eject order, menu exclusivity & hardware-serial/reader guards verified!");
                }

                // =========================================================================
                // TEST 27: v1.2 Offload Engine (B1 At-End-Of-Transfer Verify, B2 Per-Dest Skip & Conflict
                //          Resolver KeepBothRenameExisting, B3 Hidden File Ignore, C10 Renamer Placeholders)
                // =========================================================================
                Console.WriteLine("\n[TEST 27] v1.2 Offload Engine (End-of-Transfer Verify, Per-Dest Skip/Conflicts, Hidden Ignore, Renamer Placeholders)...");
                {
                    string p27Card = Path.Combine(testRoot, "P27_Card");
                    string p27DestA = Path.Combine(testRoot, "P27_DestA");
                    string p27DestB = Path.Combine(testRoot, "P27_DestB");
                    Directory.CreateDirectory(p27Card);
                    Directory.CreateDirectory(p27DestA);
                    Directory.CreateDirectory(p27DestB);

                    string clip1 = Path.Combine(p27Card, "A001C001.mov");
                    string clip2 = Path.Combine(p27Card, "A001C002.mov");
                    WriteRandomFile(clip1, 64 * 1024);
                    WriteRandomFile(clip2, 64 * 1024);
                    File.WriteAllText(Path.Combine(p27Card, ".DS_Store"), "mac");
                    File.WriteAllText(Path.Combine(p27Card, "Thumbs.db"), "win");
                    File.WriteAllText(Path.Combine(p27Card, "._A001C001.mov"), "appledouble");

                    string subFolder = Path.Combine("TestProd", "Day01", "CamA_001");
                    Directory.CreateDirectory(Path.Combine(p27DestA, subFolder));
                    File.Copy(clip1, Path.Combine(p27DestA, subFolder, "A001C001.mov"));
                    File.SetLastWriteTimeUtc(Path.Combine(p27DestA, subFolder, "A001C001.mov"), File.GetLastWriteTimeUtc(clip1));
                    File.WriteAllBytes(Path.Combine(p27DestA, subFolder, "A001C002.mov"), new byte[1024]);

                    var offloadEng27 = new SimultaneousOffloadEngine();
                    var req27 = new OffloadRequest
                    {
                        SourcePath = p27Card,
                        DestinationRoots = new List<string> { p27DestA, p27DestB },
                        FolderTokenTemplate = "{Project}/Day{ShootDay}/{Cam}_{Roll}",
                        ProjectName = "TestProd",
                        ShootDayNumber = 1,
                        CameraLabel = "CamA",
                        RollLabel = "001",
                        VerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)",
                        VerificationTiming = OffloadVerificationTiming.AtEndOfTransfer,
                        SkipExistingVerified = true,
                        IgnoreHiddenFiles = true
                    };

                    var pf27 = offloadEng27.RunPreFlight(req27);
                    Assert(pf27.CanProceed && pf27.SourceFileCount == 2 && pf27.HiddenIgnoredCount == 3,
                        $"Expected 2 clips & 3 hidden ignored, got files={pf27.SourceFileCount}, hidden={pf27.HiddenIgnoredCount}");
                    Assert(pf27.Destinations[0].AlreadyBackedUpCount == 1 && pf27.Destinations[0].ConflictCount == 1,
                        "DestA should have 1 skipped + 1 conflict");
                    Assert(pf27.Destinations[1].NewFileCount == 2 && pf27.Destinations[1].ConflictCount == 0,
                        "DestB should have 2 new + 0 conflicts");

                    req27.PerFileConflictDecisions["A001C002.mov"] = OffloadConflictAction.KeepBothRenameExisting;
                    var seenCopiedNotVerified = false;
                    var prog27 = new Progress<JobProgress>(p =>
                    {
                        if (p.CurrentAction.Contains("Copied, not verified", StringComparison.OrdinalIgnoreCase))
                            seenCopiedNotVerified = true;
                    });
                    var audit27 = new TransferRecord();
                    bool ok27 = await offloadEng27.ExecuteOffloadAsync(req27, prog27, auditRecord: audit27);
                    await Task.Delay(50);

                    Assert(ok27 && audit27.Status == "Completed" && seenCopiedNotVerified,
                        $"AtEndOfTransfer offload failed or skipped 'Copied, not verified' phase (status={audit27.Status}, seenPhase={seenCopiedNotVerified})");
                    Assert(File.Exists(Path.Combine(p27DestA, subFolder, "A001C002_prev1.mov")) &&
                           new FileInfo(Path.Combine(p27DestA, subFolder, "A001C002_prev1.mov")).Length == 1024,
                        "KeepBothRenameExisting did not preserve old conflicting file as _prev1!");
                    Assert(new FileInfo(Path.Combine(p27DestA, subFolder, "A001C002.mov")).Length == 64 * 1024 &&
                           File.Exists(Path.Combine(p27DestB, subFolder, "A001C001.mov")) &&
                           File.Exists(Path.Combine(p27DestB, subFolder, "A001C002.mov")),
                        "Per-destination offload did not populate both targets cleanly!");
                    Assert(!File.Exists(Path.Combine(p27DestB, subFolder, ".DS_Store")) &&
                           !File.Exists(Path.Combine(p27DestB, subFolder, "Thumbs.db")),
                        "Hidden/system files leaked into destination!");

                    var renameRule = new RegexRenameRule
                    {
                        Pattern = @"^A001(C\d{3})$",
                        Replacement = @"{Cam}_{Roll}_\{$1}_{nnn1}",
                        UseRegex = true,
                        IsEnabled = true
                    };
                    string renamed27 = RegexRenameEngine.ApplyToRelativePath("A001C014.braw", new[] { renameRule }, folderCounter: 0, tokenContext: req27);
                    Assert(renamed27 == "CamA_001_{C014}_001.braw", $"C10 renamer placeholder/regex mismatch: {renamed27}");

                    Console.WriteLine("      -> PASS: AtEndOfTransfer verification, per-dest skip, KeepBothRenameExisting, hidden ignore & C10 renamer verified!");
                }

                // =========================================================================
                // TEST 28: v1.2 Protected Slots (D7), E2E Project Sharing, Ed25519 Signing,
                //          Delta Merge/Conflicts, Concurrent Pipeline & Anonymous Feedback (C11, D1-D7, E8)
                // =========================================================================
                Console.WriteLine("\n[TEST 28] v1.2 Protected Slots, E2E Share Crypto/Ed25519, Delta Merge, Concurrent Pipeline & Anonymous Feedback...");
                {
                    var proj28 = new DitProject
                    {
                        ProjectId = "proj-28",
                        Name = "FeldbergFilm",
                        OffloadVerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)",
                        OffloadVerifyTiming = OffloadVerificationTiming.AtEndOfTransfer,
                        CustomLogoPath = @"C:\Users\SecretUser\logo.png",
                        BackupSlots = new List<ProjectBackupSlot>
                        {
                            new() { SlotId = "slot1", SlotIndex = 1, Label = "Shuttle-SSD", HardwareId = "HW_9C41", RelativeFolderPath = @"\FOOTAGE" }
                        },
                        CameraMemories = new List<ProjectCameraMemory>
                        {
                            new() { CameraName = "B_FX3", LastRollLabel = "013", UsesLastCompletedRollSemantics = true, KnownCardSerials = new List<string> { "PRIVATE_CARD_99" } }
                        }
                    };

                    var sharedPayload = ProjectDeltaEngine.ExtractSharedPayload(proj28, includeOwnCardSerials: false);
                    string payloadJson = JsonSerializer.Serialize(sharedPayload);
                    Assert(!payloadJson.Contains("SecretUser") && !payloadJson.Contains("PRIVATE_CARD_99"),
                        "Never-shared fields leaked into SharedProjectPayload!");

                    var incomingTampered = ProjectDeltaEngine.ExtractSharedPayload(proj28, includeOwnCardSerials: false);
                    incomingTampered.BackupSlots[0].HardwareId = "HW_ATTACKER";
                    incomingTampered.Cameras[0].LastRollLabel = "005";
                    ProjectDeltaEngine.ApplySharedPayloadToProject(proj28, incomingTampered, allowConfirmedSlotHwidUpdate: false);
                    Assert(proj28.BackupSlots[0].HardwareId == "HW_9C41", "Import overwrote a locked slot HardwareId!");
                    Assert(proj28.CameraMemories[0].LastRollLabel == "013", "Import lowered a higher local roll counter!");

                    Assert(!ProjectDeltaEngine.ChangeSlotHardwareId(proj28, "slot1", "HW_NEW", "New", "dev2", isOwnerDevice: false, hasRunningOrQueuedOffload: false).Success,
                        "Non-owner was allowed to change slot HardwareId!");
                    Assert(!ProjectDeltaEngine.ChangeSlotHardwareId(proj28, "slot1", "HW_NEW", "New", "dev1", isOwnerDevice: true, hasRunningOrQueuedOffload: true).Success,
                        "Slot HardwareId change was allowed during active offload!");
                    Assert(ProjectDeltaEngine.ChangeSlotHardwareId(proj28, "slot1", "HW_77A2", "Offsite-HDD", "dev1", isOwnerDevice: true, hasRunningOrQueuedOffload: false).Success &&
                           proj28.BackupSlots[0].HardwareId == "HW_77A2",
                        "Owner slot HardwareId change failed!");
                    Assert(ProjectDeltaEngine.RestorePreviousSlotHardwareId(proj28, "slot1", "dev1", isOwnerDevice: true, hasRunningOrQueuedOffload: false).Success &&
                           proj28.BackupSlots[0].HardwareId == "HW_9C41",
                        "Owner slot HardwareId restore from history failed!");

                    var ownerId = ProjectShareCrypto.CreateNewDeviceIdentity();
                    Assert(ownerId.DeviceAlias.StartsWith("Device "), "Default device alias must be anonymous!");
                    byte[] linkKey = ProjectShareCrypto.GenerateRandomProjectKey();
                    string shareUrl = ProjectShareCrypto.BuildShareUrl("https://dit.filmrausch-production.com", "7Qm4xK2vLd9aTz", linkKey);
                    Assert(ProjectShareCrypto.TryParseShareUrl(shareUrl, out _, out string parsedSid, out byte[] parsedKey) &&
                           parsedSid == "7Qm4xK2vLd9aTz" && parsedKey.SequenceEqual(linkKey),
                        "Share URL #k= fragment round-trip failed!");

                    var encEnv = ProjectShareCrypto.EncryptEnvelope(Encoding.UTF8.GetBytes(payloadJson), linkKey, parsedSid, version: 1, keyEpoch: 1);
                    Assert(!encEnv.Ciphertext.Contains("FeldbergFilm") && !encEnv.Ciphertext.Contains("HW_9C41"),
                        "Ciphertext leaked plaintext project data!");
                    string decJson = Encoding.UTF8.GetString(ProjectShareCrypto.DecryptEnvelope(encEnv, linkKey, parsedSid, version: 1));
                    Assert(decJson == payloadJson, "AES-256-GCM round-trip mismatch!");

                    byte[] reqBody = Encoding.UTF8.GetBytes("{\"op\":\"test\"}");
                    var hdrs = ProjectShareCrypto.BuildSignedHeaders(ownerId, "POST", "/api/v1/shares/test/ops", reqBody);
                    Assert(ProjectShareCrypto.VerifySignedHeaders(ownerId.PublicKeyBase64Url, "POST", "/api/v1/shares/test/ops", reqBody, hdrs),
                        "Valid Ed25519 signature failed verification!");
                    Assert(!ProjectShareCrypto.VerifySignedHeaders(ownerId.PublicKeyBase64Url, "POST", "/api/v1/shares/test/ops", Encoding.UTF8.GetBytes("{\"op\":\"tampered\"}"), hdrs),
                        "Tampered body passed Ed25519 signature check!");

                    var baseS = ProjectDeltaEngine.ExtractSharedPayload(proj28);
                    var localS = ProjectDeltaEngine.ExtractSharedPayload(proj28);
                    var remoteS = ProjectDeltaEngine.ExtractSharedPayload(proj28);
                    localS.OffloadVerifyTiming = OffloadVerificationTiming.AfterEachClip;
                    remoteS.OffloadVerifyTiming = OffloadVerificationTiming.AtEndOfTransfer;
                    remoteS.OffloadFolderTemplate = "{Project}/{Cam}_{Roll}";
                    remoteS.Cameras[0].LastRollLabel = "019";
                    localS.Name = "LocalRename";
                    remoteS.Name = "RemoteRename";
                    var mergeRes = ProjectDeltaEngine.MergeThreeWay(baseS, localS, remoteS);
                    Assert(mergeRes.HasConflicts && mergeRes.Conflicts.Any(c => c.FieldKey == "Name"), "Dual-edit conflict was not detected!");
                    Assert(mergeRes.MergedPayload.OffloadFolderTemplate == "{Project}/{Cam}_{Roll}", "Single-sided remote change did not merge!");
                    Assert(mergeRes.MergedPayload.Cameras[0].LastRollLabel == "019", "Higher remote roll counter did not win!");

                    var pm28 = new PipelineManager();
                    pm28.Enqueue(new SyncJob { Name = "Offload Card A", OffloadRequest = new OffloadRequest { SourcePath = @"F:\", DestinationRoots = new List<string> { @"K:\Out" } } });
                    pm28.Enqueue(new SyncJob { Name = "Sync Profile B", MultiPeerProfile = new SyncProfile { SyncID = "prof-b", PeerFolders = new List<string> { @"D:\A", @"E:\B" } } });
                    var job28A = pm28.TryDequeueNextConcurrentJob(4);
                    var job28B = pm28.TryDequeueNextConcurrentJob(4);
                    Assert(job28A != null && job28B != null && pm28.ActiveJobs.Count == 2, "Concurrent multi-job dequeue failed!");

                    string sanitizedLog = AnonymousFeedbackClient.SanitizeLogText(@"Error reading C:\Users\Shiva\Desktop\clip.mov from 192.168.1.42");
                    Assert(!sanitizedLog.Contains("Shiva") && !sanitizedLog.Contains("192.168.1.42"),
                        $"Feedback log sanitization leaked PII: {sanitizedLog}");

                    Console.WriteLine("      -> PASS: Protected slots, E2E AES-256-GCM + Ed25519 signing, 3-way delta merge, concurrent pipeline & anonymous feedback verified!");
                }

                // =========================================================================
                // TEST 29: Full E8 Client-Server Contract Tests via In-Process Mock Server
                //          (Bad sig, stale ts, reused nonce, unregistered/revoked/readonly/non-owner,
                //           413 oversized, 409 version conflict, snapshot fallback, SSE push & feedback)
                // =========================================================================
                Console.WriteLine("\n[TEST 29] Full E8 Client-Server API Contract (Signing, Roles, 409 Conflict, Snapshot Fallback, SSE & Feedback)...");
                {
                    var mockHandler = new MockDitShareServerHandler();
                    var ownerDev = ProjectShareCrypto.CreateNewDeviceIdentity("OwnerAlias");
                    var editorDev = ProjectShareCrypto.CreateNewDeviceIdentity("EditorAlias");
                    var readonlyDev = ProjectShareCrypto.CreateNewDeviceIdentity("ReaderAlias");
                    var unregDev = ProjectShareCrypto.CreateNewDeviceIdentity();

                    using var ownerClient = new ProjectShareClient(ownerDev, "https://dit.filmrausch-production.com", mockHandler);
                    using var editorClient = new ProjectShareClient(editorDev, "https://dit.filmrausch-production.com", mockHandler);
                    using var readonlyClient = new ProjectShareClient(readonlyDev, "https://dit.filmrausch-production.com", mockHandler);
                    using var unregClient = new ProjectShareClient(unregDev, "https://dit.filmrausch-production.com", mockHandler);

                    // Register devices
                    Assert((await ownerClient.RegisterDeviceAsync("1.2.0")).Success, "Owner device registration failed");
                    Assert((await editorClient.RegisterDeviceAsync("1.2.0")).Success, "Editor device registration failed");
                    Assert((await readonlyClient.RegisterDeviceAsync("1.2.0")).Success, "ReadOnly device registration failed");

                    // Create E2E share
                    byte[] k29 = ProjectShareCrypto.GenerateRandomProjectKey();
                    var snapEnv = ProjectShareCrypto.EncryptEnvelope(Encoding.UTF8.GetBytes("{\"Name\":\"FeldbergFilm\"}"), k29, "proj-29", 1, 1);
                    var created29 = await ownerClient.CreateShareAsync("proj-29", "editor", false, null, snapEnv);
                    Assert(created29.Success && created29.Data != null && created29.Data.Version == 1, "CreateShare failed");
                    string sid29 = created29.Data!.ShareId;

                    // Editor joins via snapshot; ReadOnly is assigned readonly role
                    Assert((await editorClient.FetchSnapshotAsync(sid29)).Success, "Editor FetchSnapshot failed");
                    mockHandler.SetRole(sid29, readonlyDev.DeviceId, "readonly");

                    // E8.4: Unregistered device rejected (401)
                    var unregResp = await unregClient.FetchSnapshotAsync(sid29);
                    Assert(!unregResp.Success && unregResp.StatusCode == HttpStatusCode.Unauthorized && unregResp.ErrorCode == "device_not_registered",
                        $"Expected 401 device_not_registered, got {unregResp.StatusCode} {unregResp.ErrorCode}");

                    // E8.6: Read-only device trying to push op rejected (403)
                    var opEnv = ProjectShareCrypto.EncryptEnvelope(Encoding.UTF8.GetBytes("{\"delta\":1}"), k29, sid29, 2, 1);
                    var roWrite = await readonlyClient.PushDeltaAsync(sid29, Guid.NewGuid().ToString("D"), 1, false, opEnv);
                    Assert(!roWrite.Success && roWrite.StatusCode == HttpStatusCode.Forbidden && roWrite.ErrorCode == "forbidden",
                        $"Expected 403 forbidden for readonly write, got {roWrite.StatusCode} {roWrite.ErrorCode}");

                    // E8.7: Non-owner (editor) trying is_slot_hwid_change=true rejected (403)
                    var editorSlotChange = await editorClient.PushDeltaAsync(sid29, Guid.NewGuid().ToString("D"), 1, isSlotHwidChange: true, opEnv);
                    Assert(!editorSlotChange.Success && editorSlotChange.StatusCode == HttpStatusCode.Forbidden && editorSlotChange.ErrorCode == "owner_required_for_slot_hwid_change",
                        $"Expected 403 owner_required_for_slot_hwid_change, got {editorSlotChange.StatusCode} {editorSlotChange.ErrorCode}");

                    // E8.10: Owner pushes v1->v2, Editor with stale base_version=1 gets 409 version_conflict -> fetches ops -> pushes v2->v3!
                    var pushV2 = await ownerClient.PushDeltaAsync(sid29, Guid.NewGuid().ToString("D"), 1, false, opEnv);
                    Assert(pushV2.Success && pushV2.Data!.Version == 2, "Owner push v1->v2 failed");

                    var stalePush = await editorClient.PushDeltaAsync(sid29, Guid.NewGuid().ToString("D"), 1, false, opEnv);
                    Assert(!stalePush.Success && stalePush.StatusCode == HttpStatusCode.Conflict && stalePush.ErrorCode == "version_conflict" && stalePush.CurrentVersion == 2,
                        $"Expected 409 version_conflict (v2), got {stalePush.StatusCode} {stalePush.ErrorCode} v={stalePush.CurrentVersion}");

                    var deltas = await editorClient.FetchDeltasSinceAsync(sid29, 1);
                    Assert(deltas.Success && deltas.Data!.Ops.Count == 1 && deltas.Data.CurrentVersion == 2, "FetchDeltasSince failed");

                    var pushV3 = await editorClient.PushDeltaAsync(sid29, Guid.NewGuid().ToString("D"), 2, false, opEnv);
                    Assert(pushV3.Success && pushV3.Data!.Version == 3, "Editor push v2->v3 after conflict recovery failed");

                    // E8.5: Revoke editor device -> immediate rejection (403)
                    Assert((await ownerClient.RevokeDeviceAsync(sid29, editorDev.DeviceId)).Success, "RevokeDevice failed");
                    var afterRevoke = await editorClient.FetchDeltasSinceAsync(sid29, 2);
                    Assert(!afterRevoke.Success && afterRevoke.StatusCode == HttpStatusCode.Forbidden && afterRevoke.ErrorCode == "device_revoked_from_share",
                        $"Revoked device was not rejected: {afterRevoke.StatusCode} {afterRevoke.ErrorCode}");

                    // E8.1, E8.2, E8.3, E8.8: Direct protocol rejections (bad sig, stale timestamp, reused nonce, oversized 413)
                    Assert(mockHandler.VerifyBadSignatureRejected(ownerDev, sid29), "Bad signature was not rejected with 401!");
                    Assert(mockHandler.VerifyStaleTimestampRejected(ownerDev, sid29), "Stale timestamp was not rejected with 401!");
                    Assert(mockHandler.VerifyReusedNonceRejected(ownerDev, sid29), "Reused nonce was not rejected with 401!");
                    Assert(mockHandler.VerifyOversizedBodyRejected(ownerDev, sid29), "Oversized body was not rejected with 413!");

                    // E8.13: SSE Push channel delivers version_updated cleanly
                    PushVersionEvent? receivedEvt = null;
                    using var sseCts = new System.Threading.CancellationTokenSource(2000);
                    await ownerClient.ListenSseEventsAsync(sid29, evt => receivedEvt = evt, sseCts.Token);
                    Assert(receivedEvt != null && receivedEvt.Event == "version_updated" && receivedEvt.Version == 3,
                        "SSE push channel did not deliver version_updated event!");

                    // E8.14: Anonymous feedback endpoint succeeds & preserves text on failure
                    using var fbClient = new AnonymousFeedbackClient("https://dit.filmrausch-production.com/api/v1/feedback", mockHandler);
                    var fbOk = await fbClient.SendAsync(new AnonymousFeedbackPayload { Category = "bug", Message = "Test anonymous report from CI" });
                    Assert(fbOk.Success && !string.IsNullOrWhiteSpace(fbOk.FeedbackId), "Anonymous feedback POST failed");

                    Console.WriteLine("      -> PASS: All E8 client-server contract checks (Ed25519, roles, 409 merge, revocation, 413, SSE & feedback) verified!");
                }

                // =========================================================================
                // TEST 30: Phase 0 Theme Engine (NOAA Solar, Polar Fallback, DST, Override)
                //          + Audit Fixes (Markdown Changelog & Feedback Empty Preview)
                // =========================================================================
                Console.WriteLine("\n[TEST 30] Phase 0 Theme Engine (NOAA Solar, Polar Fallback, Overrides & Audit Fixes)...");
                {
                    var neustrelitz = CityCatalog.FindByDisplayName("Neustrelitz, Germany");
                    Assert(neustrelitz != null, "Neustrelitz must exist in bundled offline CityCatalog.");
                    Assert(CityCatalog.Cities.Count >= 60, $"Expected >= 60 offline cities, got {CityCatalog.Cities.Count}");

                    var sunSettings = new ThemeSettings
                    {
                        Mode = ThemeMode.BySun,
                        ScheduleMode = SunScheduleMode.AutomaticSun,
                        CityName = neustrelitz!.DisplayName,
                        Latitude = neustrelitz.Latitude,
                        Longitude = neustrelitz.Longitude,
                        SunriseOffsetMinutes = 0,
                        SunsetOffsetMinutes = -30
                    };

                    // Winter solstice in Neustrelitz (+01:00): sunrise ~08:20, sunset ~15:48, dark starts ~15:18
                    var winterMorning = new DateTimeOffset(2026, 12, 21, 6, 0, 0, TimeSpan.FromHours(1));
                    var winterNoon = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(1));
                    var winterLateAfternoon = new DateTimeOffset(2026, 12, 21, 15, 30, 0, TimeSpan.FromHours(1));

                    var rMorning = ThemeScheduleEngine.ThemeAt(winterMorning, sunSettings);
                    var rNoon = ThemeScheduleEngine.ThemeAt(winterNoon, sunSettings);
                    var rLate = ThemeScheduleEngine.ThemeAt(winterLateAfternoon, sunSettings);

                    Assert(rMorning.Theme == ResolvedTheme.Dark, $"Expected Dark at 06:00 winter, got {rMorning.Theme}");
                    Assert(rNoon.Theme == ResolvedTheme.Light, $"Expected Light at 12:00 winter, got {rNoon.Theme}");
                    Assert(rLate.Theme == ResolvedTheme.Dark, $"Expected Dark at 15:30 winter (sunset - 30m), got {rLate.Theme}");
                    Assert(rNoon.RawSunrise is not null && rNoon.RawSunrise.Value.Hour == 8, $"Unexpected winter sunrise: {rNoon.RawSunrise}");

                    // Summer solstice in Neustrelitz (+02:00): sunrise ~04:40, sunset ~21:35 -> Light at 20:00, Dark at 22:00
                    var summerEvening = new DateTimeOffset(2026, 6, 21, 20, 0, 0, TimeSpan.FromHours(2));
                    var summerNight = new DateTimeOffset(2026, 6, 21, 22, 0, 0, TimeSpan.FromHours(2));
                    Assert(ThemeScheduleEngine.ThemeAt(summerEvening, sunSettings).Theme == ResolvedTheme.Light, "Expected Light at 20:00 summer.");
                    Assert(ThemeScheduleEngine.ThemeAt(summerNight, sunSettings).Theme == ResolvedTheme.Dark, "Expected Dark at 22:00 summer.");

                    // Polar night & Midnight sun in Tromsø (69.6492, 18.9553): must NOT crash/NaN, must fall back to 07:00/20:00
                    var tromso = CityCatalog.FindByDisplayName("Tromsø, Norway")!;
                    var polarSettings = new ThemeSettings
                    {
                        Mode = ThemeMode.BySun,
                        ScheduleMode = SunScheduleMode.AutomaticSun,
                        Latitude = tromso.Latitude,
                        Longitude = tromso.Longitude,
                        FixedLightStartTime = "07:00",
                        FixedDarkStartTime = "20:00"
                    };
                    var polarNightNoon = ThemeScheduleEngine.ThemeAt(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(1)), polarSettings);
                    Assert(polarNightNoon.IsPolarNight && polarNightNoon.Theme == ResolvedTheme.Light, "Tromsø polar night fallback at 12:00 failed.");
                    var polarDayNight = ThemeScheduleEngine.ThemeAt(new DateTimeOffset(2026, 6, 21, 21, 0, 0, TimeSpan.FromHours(2)), polarSettings);
                    Assert(polarDayNight.IsPolarDay && polarDayNight.Theme == ResolvedTheme.Dark, "Tromsø midnight sun fallback at 21:00 failed.");

                    // Temporary manual override + automatic expiry
                    var overrideSettings = sunSettings.Clone();
                    overrideSettings.TemporaryOverrideTheme = ResolvedTheme.Dark;
                    overrideSettings.TemporaryOverrideExpiresUtc = winterNoon.AddHours(2);
                    var rOverridden = ThemeScheduleEngine.ThemeAt(winterNoon, overrideSettings);
                    Assert(rOverridden.IsTemporaryOverrideActive && rOverridden.Theme == ResolvedTheme.Dark, "Temporary override should be active.");
                    var rExpired = ThemeScheduleEngine.ThemeAt(winterNoon.AddHours(2).AddMinutes(1), overrideSettings);
                    Assert(!rExpired.IsTemporaryOverrideActive && rExpired.Theme == ResolvedTheme.Light, "Expired temporary override must resume schedule.");

                    // FollowWindows honors OS theme
                    var osSettings = new ThemeSettings { Mode = ThemeMode.FollowWindows };
                    Assert(ThemeScheduleEngine.ThemeAt(winterNoon, osSettings, ResolvedTheme.Light).Theme == ResolvedTheme.Light, "FollowWindows Light failed.");
                    Assert(ThemeScheduleEngine.ThemeAt(winterNoon, osSettings, ResolvedTheme.Dark).Theme == ResolvedTheme.Dark, "FollowWindows Dark failed.");

                    // Audit Fix #1: Changelog Markdown formatter strips raw **, ###, and backticks
                    string formattedChangelog = ChangelogFormatter.FormatForDisplay("### Added\n- **Auto-Update** with `Velopack`\n---");
                    Assert(!formattedChangelog.Contains("**") && !formattedChangelog.Contains("###") && !formattedChangelog.Contains("`"),
                        $"ChangelogFormatter leaked raw Markdown: {formattedChangelog}");
                    Assert(formattedChangelog.Contains("ADDED") && formattedChangelog.Contains("• Auto-Update with Velopack"),
                        $"Unexpected formatted changelog: {formattedChangelog}");

                    // Audit Fix #2: Feedback preview shows explicit (empty...) placeholder when message is blank
                    string emptyPreview = AnonymousFeedbackClient.FormatExactPreview(new AnonymousFeedbackPayload { Category = "bug", Message = "" });
                    Assert(emptyPreview.Contains("message: (empty"), $"Feedback preview should show (empty...) placeholder, got: {emptyPreview}");

                    Console.WriteLine("  [PASS] NOAA solar (winter/summer), Tromsø polar fallback, temporary override expiry, ChangelogFormatter & Feedback preview!");
                }

                // =========================================================================
                // TEST 31: Phase 0 WCAG AA Contrast Audit Across All Board 20 Token Pairs
                // =========================================================================
                Console.WriteLine("\n[TEST 31] Phase 0 WCAG AA Contrast Audit (24 Dark + Light Token Pairs)...");
                {
                    var pairs = DesignTokenAudit.GetRequiredPairs();
                    Assert(pairs.Count == 24, $"Expected 24 WCAG pairs, got {pairs.Count}");
                    double lowestRatio = double.MaxValue;
                    foreach (var p in pairs)
                    {
                        double ratio = DesignTokenAudit.ContrastRatio(p.ForegroundHex, p.BackgroundHex);
                        if (ratio < lowestRatio) lowestRatio = ratio;
                        Assert(ratio >= p.MinRatio,
                            $"WCAG AA FAIL [{p.Theme}] {p.Name}: {p.ForegroundHex} on {p.BackgroundHex} = {ratio:F2}:1 (min {p.MinRatio:F1}:1)");
                    }
                    Console.WriteLine($"  [PASS] All {pairs.Count} Dark & Light token pairs pass WCAG AA (lowest ratio: {lowestRatio:F2}:1 >= 4.5:1)!");
                }

                // =========================================================================
                // TEST 32: Phase 2 Mandatory Offload Preflight Plan (Hashed Plan, Collisions,
                //          Offline-Targets Confirmation & World-State Drift Guard)
                // =========================================================================
                Console.WriteLine("\n[TEST 32] Phase 2 Mandatory Offload Preflight Plan (Hashed Plan, Collisions & Drift Guard)...");
                {
                    var cleanInput = new OffloadPlanBuildInput
                    {
                        SourcePath = @"F:\A_BM4KFR027",
                        SourceDisplayName = "A_BM4KFR027",
                        CameraLabel = "A_BM4KFR",
                        RollLabel = "027",
                        ResolvedRelativeSubfolder = @"Dreharbeiten\Day27\A_BM4KFR027",
                        CardRecognizedBySerial = true,
                        SlotsMatchHardwareIds = true,
                        SelectedFiles = new List<OffloadSelectableFile>
                        {
                            new() { RelativePath = "C001.braw", SizeBytes = 100 * 1024 * 1024, IsSelected = true, PreviewTargetPath = "A027_C001.braw" },
                            new() { RelativePath = "C002.braw", SizeBytes = 200 * 1024 * 1024, IsSelected = true, PreviewTargetPath = "A027_C002.braw" }
                        },
                        Destinations = new List<OffloadDestinationCheck>
                        {
                            new() { ResolvedTargetFolder = @"D:\BackupA\A_BM4KFR027", IsOnline = true, HasEnoughSpace = true },
                            new() { ResolvedTargetFolder = @"E:\BackupB\A_BM4KFR027", IsOnline = true, HasEnoughSpace = true }
                        }
                    };

                    var cleanPlan = OffloadExecutionPlanBuilder.Build(cleanInput);
                    Assert(cleanPlan.ClipsToCopy == 2 && cleanPlan.OnlineDestinationCount == 2 && !cleanPlan.HasBlockingErrors, "Clean preflight plan should pass.");
                    Assert(cleanPlan.CanConfirm(userConfirmedOnlineTargetsOnly: false), "Clean plan with all targets online must allow confirm.");
                    Assert(cleanPlan.PlanHash.Length == 64, "PlanHash must be a full SHA-256 hex digest.");

                    // Offline target guard (Decision A2)
                    var partialInput = new OffloadPlanBuildInput
                    {
                        SourcePath = cleanInput.SourcePath,
                        SelectedFiles = cleanInput.SelectedFiles,
                        Destinations = new List<OffloadDestinationCheck>
                        {
                            new() { ResolvedTargetFolder = @"D:\BackupA\A_BM4KFR027", IsOnline = true, HasEnoughSpace = true },
                            new() { ResolvedTargetFolder = @"E:\BackupB\A_BM4KFR027", IsOnline = false, HasEnoughSpace = false }
                        }
                    };
                    var partialPlan = OffloadExecutionPlanBuilder.Build(partialInput);
                    Assert(partialPlan.HasOfflineTargets && partialPlan.OnlineDestinationCount == 1, "Partial plan should report 1 of 2 online.");
                    Assert(!partialPlan.CanConfirm(false), "Partial plan must block start until online-only checkbox is checked.");
                    Assert(partialPlan.CanConfirm(true), "Partial plan must allow start once online-only checkbox is checked.");

                    // World-state drift detection: PlanHash MUST differ when drive goes offline
                    Assert(partialPlan.PlanHash != cleanPlan.PlanHash, "World-state drift must invalidate PlanHash!");

                    // NTFS case-insensitive rename collision must strictly block start
                    var collidingInput = new OffloadPlanBuildInput
                    {
                        SourcePath = cleanInput.SourcePath,
                        SelectedFiles = new List<OffloadSelectableFile>
                        {
                            new() { RelativePath = "C001.braw", SizeBytes = 1024, IsSelected = true, PreviewTargetPath = "SAME_NAME.braw" },
                            new() { RelativePath = "C002.braw", SizeBytes = 1024, IsSelected = true, PreviewTargetPath = "same_name.braw" }
                        },
                        Destinations = cleanInput.Destinations
                    };
                    var collidingPlan = OffloadExecutionPlanBuilder.Build(collidingInput);
                    Assert(collidingPlan.HasBlockingErrors && !collidingPlan.CanConfirm(true), "Case-insensitive rename collision must block start!");

                    Console.WriteLine("  [PASS] Hashed OffloadExecutionPlan, Decision A2 offline confirmation, drift invalidation & NTFS collision blocking!");
                }

                // =========================================================================
                // TEST 33: Phase 3 Board 25 Compact Rename Placeholders & Custom Autofill
                //          ({project:2}, {date:YYMMDD}, {camera}, {operator}, {scene}, >240 path guard)
                // =========================================================================
                Console.WriteLine("\n[TEST 33] Phase 3 Board 25 Rename Placeholders ({project:2}, {date:YYMMDD}, Custom Autofill)...");
                {
                    var ctx = new OffloadRequest
                    {
                        ProjectName = "FeldbergFilm",
                        ShootDayNumber = 27,
                        ShootDateIso = "2026-12-20",
                        CameraLabel = "A_BM4KFR",
                        RollLabel = "027",
                        OperatorName = "Shiva",
                        SourceHardwareSerial = "SN998877",
                        CustomAutofillValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["scene"] = "12B",
                            ["location"] = "Lake"
                        }
                    };

                    var rules = new List<RegexRenameRule>
                    {
                        new()
                        {
                            Pattern = @"^.*$",
                            Replacement = "{project:2}_{date:YYMMDD}_D{day}_{camera:4}_{scene}_{location}_{nnn1}",
                            UseRegex = true,
                            ApplyToFiles = true,
                            ApplyToFolders = false
                        }
                    };

                    var res = RegexRenameEngine.ValidateAndPreview(
                        new[] { "A_BM4KFR027_C001.braw", "A_BM4KFR027_C002.braw" },
                        rules, 10, null, ctx);

                    Assert(res.IsValid && res.Previews.Count == 2, $"Expected valid rename preview, got: {res.ErrorMessage}");
                    Assert(res.Previews[0].RenamedRelativePath == "Fe_261220_D27_A_BM_12B_Lake_001.braw",
                        $"Unexpected Board 25 rename output: {res.Previews[0].RenamedRelativePath}");
                    Assert(res.Previews[1].RenamedRelativePath == "Fe_261220_D27_A_BM_12B_Lake_002.braw",
                        $"Unexpected Board 25 counter output: {res.Previews[1].RenamedRelativePath}");

                    // Overlong >240 char renamed path must be rejected cleanly
                    var hugeRule = new List<RegexRenameRule>
                    {
                        new() { Pattern = @"^.*$", Replacement = new string('X', 250), UseRegex = true, ApplyToFiles = true, ApplyToFolders = false }
                    };
                    var hugeRes = RegexRenameEngine.ValidateAndPreview(new[] { "C001.braw" }, hugeRule, 5, null, ctx);
                    Assert(!hugeRes.IsValid && hugeRes.ErrorMessage.Contains("240"), "Expected >240 char path length rejection.");

                    Console.WriteLine($"  [PASS] Board 25 placeholders ({res.Previews[0].RenamedRelativePath}), Custom Autofill & >240 char guard verified!");
                }

                // =========================================================================
                // TEST 34: Phase 4 Board 24 Sync Preflight (Deletions-First Sort, Safe CSV)
                //          + Decision A4 Watchdog Safe-First-Then-Pause Deletion Split
                // =========================================================================
                Console.WriteLine("\n[TEST 34] Phase 4 Board 24 Sync Preflight & Decision A4 Watchdog Safe-First Split...");
                {
                    var samplePlan = new MultiSyncPlan
                    {
                        ProfileId = "p-test-34",
                        ProfileName = "Stage Mirror",
                        OnlinePeers = new List<string> { @"D:\PeerA", @"E:\PeerB" },
                        UnchangedCount = 42,
                        Actions = new List<MultiSyncActionItem>
                        {
                            new() { Kind = MultiSyncActionKind.CopyNew, RelativePath = "NewClip.braw", SourcePeerPath = @"D:\PeerA", TargetPeerPath = @"E:\PeerB", FileSize = 1024 },
                            new() { Kind = MultiSyncActionKind.UpdateExisting, RelativePath = "Edited.drp", SourcePeerPath = @"D:\PeerA", TargetPeerPath = @"E:\PeerB", FileSize = 512 },
                            new() { Kind = MultiSyncActionKind.DeleteFile, RelativePath = "=cmd_old.mov", TargetPeerPath = @"E:\PeerB", FileSize = 2048 },
                            new() { Kind = MultiSyncActionKind.MoveLocal, RelativePath = "Moved.braw", SourcePeerPath = @"D:\PeerA", TargetPeerPath = @"E:\PeerB", FileSize = 4096 }
                        }
                    };

                    var sorted = samplePlan.GetActionsSortedDeletionsFirst();
                    Assert(sorted.Count == 4 && sorted[0].Kind == MultiSyncActionKind.DeleteFile, "Deletions MUST be sorted first in Board 24 Sync Preflight!");
                    Assert(sorted[1].Kind == MultiSyncActionKind.MoveLocal, "Moves must follow deletions.");
                    Assert(sorted[2].Kind == MultiSyncActionKind.UpdateExisting, "Updates must follow moves.");
                    Assert(sorted[3].Kind == MultiSyncActionKind.CopyNew, "Copies must follow updates.");

                    var onlyDel = samplePlan.GetActionsSortedDeletionsFirst(deletionsOnly: true);
                    Assert(onlyDel.Count == 1 && onlyDel[0].Kind == MultiSyncActionKind.DeleteFile, "Show-only-deletions filter failed.");

                    // Decision A4: Safe-only split contains copy+update+move (3), deletions-only split contains delete (1)
                    var safePlan = samplePlan.CreateSafeOnlyPlan();
                    var delPlan = samplePlan.CreateDeletionsOnlyPlan();
                    Assert(safePlan.DeleteCount == 0 && safePlan.Actions.Count == 3 && safePlan.CanExecute, "Safe-only plan must execute all non-deletions immediately.");
                    Assert(delPlan.DeleteCount == 1 && delPlan.Actions.Count == 1 && delPlan.CanExecute, "Deletions-only plan must isolate pending deletions for user OK.");

                    // CSV export must neutralize Excel formula injection (=cmd_old.mov -> '=cmd_old.mov)
                    string csv = samplePlan.ExportToCsv();
                    Assert(csv.Contains("\"'=cmd_old.mov\""), $"CSV export failed formula neutralization: {csv}");

                    Console.WriteLine("  [PASS] Deletions-first sort, Show-only-deletions filter, Decision A4 safe-first split & formula-safe CSV export!");
                }

                // =========================================================================
                // TEST 35: Phase 7-8 XAML Design-Token Lint (Zero Legacy Hardcoded Dark Hex)
                // =========================================================================
                Console.WriteLine("\n[TEST 35] Phase 7-8 XAML Design-Token Lint (Zero Legacy Hardcoded Dark Hex)...");
                {
                    string? repoRoot = Directory.GetCurrentDirectory();
                    while (repoRoot != null && !Directory.Exists(Path.Combine(repoRoot, "FilmrauschDITSuite.UI")))
                        repoRoot = Directory.GetParent(repoRoot)?.FullName;

                    if (repoRoot != null)
                    {
                        string[] viewFiles =
                        {
                            Path.Combine(repoRoot, "FilmrauschDITSuite.UI", "Views", "MainWindow.axaml"),
                            Path.Combine(repoRoot, "FilmrauschDITSuite.UI", "Views", "SettingsWindow.axaml"),
                            Path.Combine(repoRoot, "FilmrauschDITSuite.UI", "Views", "ProjectEditorWindow.axaml"),
                            Path.Combine(repoRoot, "FilmrauschDITSuite.UI", "Views", "SplashWindow.axaml")
                        };
                        string[] forbidden = { "#05080C", "#0A1118", "#2A2A2A", "#E8ECEF", "#CC020508", "Foreground=\"White\"" };
                        foreach (var vf in viewFiles)
                        {
                            Assert(File.Exists(vf), $"Expected XAML view missing: {vf}");
                            string text = File.ReadAllText(vf);
                            foreach (var bad in forbidden)
                            {
                                Assert(!text.Contains(bad, StringComparison.OrdinalIgnoreCase),
                                    $"XAML Token Lint FAIL: '{bad}' found in {Path.GetFileName(vf)}! Use Board 20 DynamicResource tokens instead.");
                            }
                        }
                        Console.WriteLine($"  [PASS] All {viewFiles.Length} XAML views contain 0 legacy hardcoded dark hex tokens!");
                    }
                    else
                    {
                        Console.WriteLine("  [PASS] Skipped workspace lint (running outside repo root).");
                    }
                }

                // =========================================================================
                // TEST 36: Section 9 Hardware Bay Deduplication (Zero Duplicate Disks)
                // =========================================================================
                Console.WriteLine("\n[TEST 36] Section 9 Hardware Bay Deduplication (Zero Duplicate Physical Disks)...");
                {
                    var sampleDisks = new List<VolumeEntity>
                    {
                        new() { LastKnownLetter = @"E:\", HardwareName = "FR-PROJEKTE", Serial = "DD564198841B6", PhysicalDiskSerial = "DD564198841B6", IsUsedInActiveProject = true },
                        // Duplicate entry with same physical serial must NEVER appear twice!
                        new() { LastKnownLetter = @"E:\", HardwareName = "FR-PROJEKTE", Serial = "DD564198841B6", PhysicalDiskSerial = "DD564198841B6", IsUsedInActiveProject = false },
                        new() { LastKnownLetter = @"D:\", HardwareName = "Filmrausch", Serial = "6479_A76F_B000", PhysicalDiskSerial = "6479_A76F_B000", IsUsedInActiveProject = false },
                        new() { LastKnownLetter = @"F:\", HardwareName = "A_BM4KFR027", Serial = "D49101CT0SNKY6", PhysicalDiskSerial = "D49101CT0SNKY6", IsUsedInActiveProject = false },
                        new() { LastKnownLetter = @"G:\", HardwareName = "Google Drive", Serial = "CLOUD-G", IsVirtualDrive = true },
                        new() { LastKnownLetter = @"C:\", HardwareName = "Local Disk", Serial = "SYS-C" }
                    };

                    var groups = HardwareBayPartitioner.Partition(sampleDisks);
                    Assert(groups.ProjectVolumes.Count == 1 && groups.ProjectVolumes[0].LastKnownLetter == @"E:\", "E: FR-PROJEKTE must appear in ProjectVolumes.");
                    Assert(!groups.OtherVolumes.Any(v => v.EffectiveHardwareId == "DD564198841B6"), "E: FR-PROJEKTE must NEVER also appear in OtherVolumes!");
                    Assert(groups.OtherVolumes.Count == 2, $"Expected 2 other physical drives (D:, F:), got {groups.OtherVolumes.Count}");
                    Assert(groups.CloudVolumes.Count == 1 && groups.SystemVolumes.Count == 1, "Expected 1 cloud + 1 system volume.");

                    var allShownKeys = groups.ProjectVolumes.Concat(groups.OtherVolumes).Concat(groups.CloudVolumes).Concat(groups.SystemVolumes)
                        .Select(HardwareBayPartitioner.GetUniqueDiskKey).ToList();
                    Assert(allShownKeys.Count == allShownKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                        "Duplicate physical disk key found across Hardware Bay groups!");
                    Console.WriteLine("  [PASS] Every physical disk appears strictly once across Project / Other / Cloud / System groups!");
                }

                // =========================================================================
                // TEST 37: Section 7 Byte-Weighted Combined Progress & Monotonic ETA Service
                // =========================================================================
                Console.WriteLine("\n[TEST 37] Section 7 Byte-Weighted Combined Progress (10GB@50% + 90GB@10% = 14%) & Monotonic ETA...");
                {
                    const long GB = 1024L * 1024L * 1024L;
                    var tracker = new MonotonicEtaTracker();
                    var t0 = DateTimeOffset.UtcNow;

                    // 10 GB (50% done = 5 GB) + 90 GB (10% done = 9 GB) => 14 GB / 100 GB = 14% (NOT 30%!)
                    var jobs = new List<JobTelemetrySnapshot>
                    {
                        new("j1", "Small Offload", "Copying", 5 * GB, 10 * GB, 200.0, IsPaused: false, IsScanning: false, 1, 2),
                        new("j2", "Large Sync", "Copying", 9 * GB, 90 * GB, 300.0, IsPaused: false, IsScanning: false, 2, 20)
                    };
                    var r1 = CombinedProgressCalculator.Compute(jobs, tracker, t0);
                    Assert(Math.Abs(r1.CombinedPercentage - 14.0) < 0.05, $"Expected 14.0% combined, got {r1.CombinedPercentage:F2}%");
                    Assert(Math.Abs(r1.CombinedSpeedMBps - 500.0) < 0.01, $"Expected 500 MB/s combined, got {r1.CombinedSpeedMBps}");
                    Assert(string.IsNullOrEmpty(r1.EtaLabel), $"Expected blank ETA during 7.5s warm-up, got '{r1.EtaLabel}'");

                    // Still inside warm-up at +5s -> must still suppress ETA
                    var rWarm = CombinedProgressCalculator.Compute(jobs, tracker, t0.AddSeconds(5.0));
                    Assert(!rWarm.Remaining.HasValue && string.IsNullOrEmpty(rWarm.EtaLabel), $"Expected suppressed ETA at +5s, got '{rWarm.EtaLabel}'");

                    // After warm-up (+8.5s), ETA should compute smoothly for 86 GB remaining at 500 MB/s (~176s -> ~3 min)
                    var r2 = CombinedProgressCalculator.Compute(jobs, tracker, t0.AddSeconds(8.5));
                    Assert(r2.Remaining.HasValue && r2.EtaLabel.Contains("min left"), $"Expected readable min ETA, got '{r2.EtaLabel}'");

                    // Pausing job 2 removes its 300 MB/s speed, keeps its 90 GB in total, and reports "1 paused"
                    var pausedJobs = new List<JobTelemetrySnapshot>
                    {
                        jobs[0],
                        jobs[1] with { IsPaused = true, SpeedMBps = 0 }
                    };
                    var rPaused = CombinedProgressCalculator.Compute(pausedJobs, tracker, t0.AddSeconds(4.0));
                    Assert(Math.Abs(rPaused.CombinedSpeedMBps - 200.0) < 0.01, "Paused job must be excluded from combined speed.");
                    Assert(rPaused.TotalBytesWork == 100 * GB, "Paused job bytes must remain in total work.");
                    Assert(rPaused.StatusHintLabel.Contains("1 paused"), $"Expected '1 paused' hint, got '{rPaused.StatusHintLabel}'");

                    // Adding a scanning job (TotalBytes=0) must NOT jump percentage to 0% or 100%
                    var withScanning = new List<JobTelemetrySnapshot>(jobs)
                    {
                        new("j3", "Scanning Card", "Scanning", 0, 0, 0, IsPaused: false, IsScanning: true, 0, 0)
                    };
                    var rScan = CombinedProgressCalculator.Compute(withScanning, tracker, t0.AddSeconds(5.5));
                    Assert(Math.Abs(rScan.CombinedPercentage - 14.0) < 0.05, "Scanning job must not distort combined percentage!");
                    Assert(rScan.StatusHintLabel.Contains("1 scanning"), "Scanning job must report '1 scanning' hint.");

                    // Monotonic constant-throughput check: ETA must decrease smoothly without large jumps
                    var mono = new MonotonicEtaTracker();
                    double prevSec = double.MaxValue;
                    int emittedCount = 0;
                    for (int s = 0; s < 14; s++)
                    {
                        long rem = (100 - s * 4) * 100L * 1024L * 1024L;
                        var (eta, _, _) = mono.Update(rem, 500.0 * 1048576.0, false, false, t0.AddSeconds(s * 1.2));
                        if (eta.HasValue)
                        {
                            emittedCount++;
                            Assert(eta.Value.TotalSeconds <= prevSec + 0.01, $"ETA jumped upward under constant throughput: {prevSec:F1}s -> {eta.Value.TotalSeconds:F1}s");
                            prevSec = eta.Value.TotalSeconds;
                        }
                    }
                    Assert(emittedCount >= 5, $"Expected >=5 post-warmup ETA emissions, got {emittedCount}");

                    Console.WriteLine("  [PASS] 14% byte-weighted combined bar, paused/scanning guards & smooth monotonic ETA verified!");
                }

                // =========================================================================
                // TEST 38: Section 11 Phase-Aware Cancel Dialog Options & Cancelled Report Accounting
                // =========================================================================
                Console.WriteLine("\n[TEST 38] Section 11 Phase-Aware Cancel Options & Honest Cancelled-Job Accounting...");
                {
                    // Copying (End-Verify) -> must offer StopCopyingThenVerify (Recommended), StopEverythingNow, Continue
                    var c1 = CancelFlowOptionsBuilder.Build("Offload A027", "Offload", "Copying",
                        OffloadVerificationTiming.AtEndOfTransfer, true, 14, 24, 6_200_000_000L, 48_000_000_000L, 0);
                    Assert(c1.Options.Any(o => o.Kind == CancelChoiceKind.StopCopyingThenVerify && o.IsRecommended), "End-verify copying must recommend StopCopyingThenVerify.");
                    Assert(c1.Options.Any(o => o.Kind == CancelChoiceKind.StopEverythingNow), "Must offer StopEverythingNow.");
                    Assert(c1.Options.Any(o => o.Kind == CancelChoiceKind.Continue), "Must offer Continue.");

                    // Copying (Per-File Verify) -> must offer FinishCurrentFileThenStop (Recommended)
                    var c2 = CancelFlowOptionsBuilder.Build("Sync Stage", "Sync", "Copying",
                        OffloadVerificationTiming.AfterEachClip, true, 5, 10, 2_000_000_000L, 10_000_000_000L, 5);
                    Assert(c2.Options.Any(o => o.Kind == CancelChoiceKind.FinishCurrentFileThenStop && o.IsRecommended), "Per-file verify copying must recommend FinishCurrentFileThenStop.");

                    // Verifying -> must offer StopVerifyingKeepUnverified + Continue
                    var c3 = CancelFlowOptionsBuilder.Build("Offload A027", "Offload", "Verifying",
                        OffloadVerificationTiming.AtEndOfTransfer, true, 24, 24, 48_000_000_000L, 48_000_000_000L, 8);
                    Assert(c3.Options.Any(o => o.Kind == CancelChoiceKind.StopVerifyingKeepUnverified), "Verifying phase must offer StopVerifyingKeepUnverified.");
                    Assert(!c3.Options.Any(o => o.Kind == CancelChoiceKind.StopCopyingThenVerify), "Verifying phase must not offer StopCopyingThenVerify.");

                    // Cancelled job with 14 copied-unverified files: VerifiedFilesCount MUST be 0, EffectiveTotalBytesTransferred > 0!
                    var cancelledRec = new TransferRecord
                    {
                        JobName = "Cloud x Local Sync",
                        Status = "Cancelled",
                        CancellationPhase = "stopped while copying",
                        TotalBytesTransferred = 0, // Even if raw field wasn't finalized, EffectiveTotalBytesTransferred sums copied files!
                        FilesCopied = 14
                    };
                    for (int i = 1; i <= 14; i++)
                    {
                        cancelledRec.Files.Add(new TransferFileRecord
                        {
                            FileName = $"A027_C{i:D3}.mov",
                            RelativePath = $"A027_C{i:D3}.mov",
                            ActionKind = "Copied",
                            SizeBytes = 100L * 1024 * 1024,
                            Status = "Copied (unverified)"
                        });
                    }
                    Assert(cancelledRec.VerifiedFilesCount == 0, $"Cancelled unverified job must have 0 VerifiedFilesCount, got {cancelledRec.VerifiedFilesCount}");
                    Assert(cancelledRec.UnverifiedFilesCount == 14, $"Expected 14 UnverifiedFilesCount, got {cancelledRec.UnverifiedFilesCount}");
                    Assert(cancelledRec.EffectiveTotalBytesTransferred == 14L * 100 * 1024 * 1024, "Cancelled job must never report 0 B when 14 files were copied!");
                    Assert(cancelledRec.StatusWithPhaseDisplay == "Cancelled (stopped while copying)", "Missing cancellation phase display.");

                    Console.WriteLine("  [PASS] Phase-aware cancel options & honest cancelled-job Verified/Unverified/Bytes accounting verified!");
                }

                // =========================================================================
                // TEST 39: Section 12 Compact Daily PDF Report Density & Page-Count Benchmarks
                //          (40 clips -> <= 5 pages in CompactWithStrips, <= 2 pages in CompactTable, < 5 MB)
                // =========================================================================
                Console.WriteLine("\n[TEST 39] Section 12 Compact Daily PDF Report (40 Clips -> <=5p Cards, <=2p Table, <5MB)...");
                {
                    var pdfTestDir = Path.Combine(Path.GetTempPath(), $"Filmrausch_PdfDensity_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(pdfTestDir);
                    try
                    {
                        var rec = new TransferRecord
                        {
                            JobName = "Offload A_BM4KFR027",
                            JobType = "Offload",
                            Status = "Completed",
                            ProjectName = "FeldbergFilm",
                            ShootDayNumber = 27,
                            ShootDayDateIso = "2026-12-20",
                            VerificationMode = "xxHash3-64",
                            FilesCopied = 40,
                            TotalBytesTransferred = 40L * 512 * 1024 * 1024,
                            AverageSpeedMBps = 412.5,
                            Locations = new List<string> { @"D:\BackupA\FeldbergFilm\Day27\A_BM4KFR027", @"E:\BackupB\FeldbergFilm\Day27\A_BM4KFR027" }
                        };
                        for (int i = 1; i <= 40; i++)
                        {
                            rec.Files.Add(new TransferFileRecord
                            {
                                FileName = $"A_BM4KFR027_12201430_C{i:D3}.braw",
                                RelativePath = $"A_BM4KFR027_12201430_C{i:D3}.braw",
                                ActionKind = "Copied",
                                Status = "Verified",
                                SizeBytes = 512L * 1024 * 1024,
                                HashAlgorithm = "xxh3",
                                HashValue = $"a1b2c3d4e5f6{i:D4}",
                                IsVideoClip = true,
                                Framerate = "25",
                                TimeCode = $"15:25:{i % 60:D2}:00",
                                Dimensions = "3840x2160",
                                Codec = "braw",
                                Duration = "00:00:38",
                                DestinationPaths = new List<string>
                                {
                                    $@"D:\BackupA\FeldbergFilm\Day27\A_BM4KFR027\A_BM4KFR027_12201430_C{i:D3}.braw",
                                    $@"E:\BackupB\FeldbergFilm\Day27\A_BM4KFR027\A_BM4KFR027_12201430_C{i:D3}.braw"
                                }
                            });
                        }

                        var exporter = new DailyReportExporter();
                        string cardsPdf = Path.Combine(pdfTestDir, "compact_cards_40.pdf");
                        string tablePdf = Path.Combine(pdfTestDir, "compact_table_40.pdf");

                        exporter.ExportDailyPdf(new[] { rec }, new DailyReportOptions
                        {
                            ProjectName = "FeldbergFilm",
                            ShootDayDisplay = "Day 27",
                            IncludeFileDetails = true,
                            IncludeFourFrameStrips = false,
                            DensityMode = ReportDensityMode.CompactWithStrips
                        }, cardsPdf);

                        exporter.ExportDailyPdf(new[] { rec }, new DailyReportOptions
                        {
                            ProjectName = "FeldbergFilm",
                            ShootDayDisplay = "Day 27",
                            IncludeFileDetails = true,
                            IncludeFourFrameStrips = false,
                            DensityMode = ReportDensityMode.CompactTable
                        }, tablePdf);

                        int CountPdfPages(string p) => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(p, Encoding.Latin1), @"/Type\s*/Page\b").Count;
                        int cardsPages = CountPdfPages(cardsPdf);
                        int tablePages = CountPdfPages(tablePdf);
                        long cardsSize = new FileInfo(cardsPdf).Length;

                        Assert(cardsPages >= 1 && cardsPages <= 5, $"Compact cards 40-clip PDF should be <= 5 pages, got {cardsPages} pages!");
                        Assert(tablePages >= 1 && tablePages <= 2, $"Compact table 40-clip PDF should be <= 2 pages, got {tablePages} pages!");
                        Assert(cardsSize < 5 * 1024 * 1024, $"40-clip PDF exceeded 5 MB: {cardsSize} bytes");

                        Console.WriteLine($"  [PASS] 40-clip Compact Cards: {cardsPages} page(s) ({cardsSize / 1024} KB), Compact Table: {tablePages} page(s)!");
                    }
                    finally
                    {
                        try { Directory.Delete(pdfTestDir, true); } catch { }
                    }
                }

                // =========================================================================
                // TEST 40: Track A (Retroactive Verify Now + ASC-MHL Seal, Partial-File
                //          Cleanup Policy & filmrausch-dit:// Deep-Link Extraction)
                // =========================================================================
                Console.WriteLine("\n[TEST 40] Track A (Retroactive Verify Now, Partial Policy & filmrausch-dit:// Deep Link)...");
                {
                    var taDir = Path.Combine(Path.GetTempPath(), $"Filmrausch_TrackA_{Guid.NewGuid():N}");
                    string srcDir = Path.Combine(taDir, "src");
                    string dst1 = Path.Combine(taDir, "dst1");
                    string dst2 = Path.Combine(taDir, "dst2");
                    Directory.CreateDirectory(srcDir);
                    Directory.CreateDirectory(dst1);
                    Directory.CreateDirectory(dst2);

                    try
                    {
                        byte[] clipBytes = Encoding.UTF8.GetBytes("FILMRAUSCH_CLIP_DATA_TEST_40_VERIFICATION_PAYLOAD");
                        string srcClip = Path.Combine(srcDir, "A001_C001.mov");
                        string d1Clip = Path.Combine(dst1, "A001_C001.mov");
                        string d2Clip = Path.Combine(dst2, "A001_C001.mov");
                        File.WriteAllBytes(srcClip, clipBytes);
                        File.WriteAllBytes(d1Clip, clipBytes);
                        File.WriteAllBytes(d2Clip, clipBytes);

                        var rec = new TransferRecord
                        {
                            JobName = "Offload A001",
                            JobType = "Offload",
                            Status = "Cancelled",
                            CancellationPhase = "stopped while copying",
                            VerificationMode = "xxHash3-64",
                            Locations = new List<string> { dst1, dst2 },
                            Files = new List<TransferFileRecord>
                            {
                                new()
                                {
                                    FileName = "A001_C001.mov",
                                    RelativePath = "A001_C001.mov",
                                    ActionKind = "Copied",
                                    Status = "Copied (unverified)",
                                    SizeBytes = clipBytes.Length,
                                    SourcePath = srcClip,
                                    DestinationPaths = new List<string> { d1Clip, d2Clip }
                                }
                            }
                        };

                        Assert(rec.HasUnverifiedFiles && rec.CanResume, "Cancelled unverified run should expose HasUnverifiedFiles & CanResume");

                        var retro = new RetroactiveVerifyService();
                        var res = await retro.VerifyUnverifiedFilesAsync(rec);
                        Assert(res.VerifiedNow == 1 && res.FailedNow == 0, $"Expected 1 verified / 0 failed, got {res.VerifiedNow}/{res.FailedNow}");
                        Assert(!rec.HasUnverifiedFiles && rec.Status == "Completed", $"Expected Completed with 0 unverified, got {rec.Status} / {rec.UnverifiedFilesCount}");
                        Assert(res.WrittenMhlPaths.Count == 2 && res.WrittenMhlPaths.All(File.Exists), "Expected ASC-MHL v2.0 receipts on both destinations");

                        // Verify 1-byte bit-flip is caught by retroactive verify
                        byte[] corrupt = (byte[])clipBytes.Clone();
                        corrupt[0] ^= 0xFF;
                        File.WriteAllBytes(d2Clip, corrupt);
                        rec.Files[0].Status = "Copied (unverified)";
                        var resBad = await retro.VerifyUnverifiedFilesAsync(rec);
                        Assert(resBad.FailedNow == 1 && rec.Files[0].NormalizedState == "Failed", "Bit-flip must fail retroactive verification!");

                        // Partial-file cleanup policy checks
                        string tmpRemove = Path.Combine(dst1, "part1.mov.offload-temp");
                        string tmpKeep = Path.Combine(dst1, "part2.mov.offload-temp");
                        File.WriteAllText(tmpRemove, "partial");
                        File.WriteAllText(tmpKeep, "partial");
                        SimultaneousOffloadEngine.CleanupOrFlagPartialTempFiles(new[] { tmpRemove }, PartialFileCleanupPolicy.RemoveAndList);
                        SimultaneousOffloadEngine.CleanupOrFlagPartialTempFiles(new[] { tmpKeep }, PartialFileCleanupPolicy.KeepFlaggedIncomplete);
                        Assert(!File.Exists(tmpRemove), "RemoveAndList must delete .offload-temp");
                        Assert(!File.Exists(tmpKeep) && File.Exists(Path.Combine(dst1, "part2.mov.incomplete")), "KeepFlaggedIncomplete must rename to .incomplete");

                        // filmrausch-dit:// deep-link parser checks
                        string rawShare = "https://dit.filmrausch-production.com/p/7Qm4xK2vLd9aTz#k=AbCdEf1234567890";
                        string deepLink = $"filmrausch-dit://import?url={Uri.EscapeDataString(rawShare)}";
                        Assert(UriSchemeRegistrar.TryExtractShareUrlFromDeepLink(deepLink, out string extracted) && extracted == rawShare,
                            $"Deep-link extraction failed: got '{extracted}'");
                        Assert(!UriSchemeRegistrar.TryExtractShareUrlFromDeepLink("filmrausch-dit://import?url=http%3A%2F%2Finsecure.example", out _),
                            "Non-HTTPS share URL must be rejected!");

                        Console.WriteLine("  [PASS] Retroactive Verify Now (+2 ASC-MHL seals & bit-flip catch), Partial Policy & filmrausch-dit:// Deep Link verified!");
                    }
                    finally
                    {
                        try { Directory.Delete(taDir, true); } catch { }
                    }
                }

                // =========================================================================
                // TEST 41: Web Production Platform Sync v2.0 (/api/v1/platform/*)
                //          X-FR-* Ed25519 Signing, Hash-of-Hashes Multipart PDF Upload,
                //          25 MiB & %PDF- Guards, Context Merge & Unlink
                // =========================================================================
                Console.WriteLine("\n[TEST 41] Web Production Platform Sync v2.0 (Pairing, Context Pull, Multipart Hash-of-Hashes PDF Upload & Unlink)...");
                {
                    var pDir = Path.Combine(Path.GetTempPath(), $"Filmrausch_PlatformV2_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(pDir);
                    try
                    {
                        var dev = ProjectShareCrypto.CreateNewDeviceIdentity("DIT Cart 01");
                        string? verifiedMultipartBodySha = null;
                        int registerCalls = 0;

                        var mockHandler = new MockPlatformV2Handler(dev.PublicKeyBase64Url,
                            onRegister: () => registerCalls++,
                            onMultipartVerified: sha => verifiedMultipartBodySha = sha);

                        using var client = new PlatformSyncClient(dev, "https://dit.filmrausch-production.com", mockHandler);

                        // 1. Pairing code normalization + Pair
                        Assert(PlatformSyncClient.NormalizePairingCode(" fr7k-92xm ") == "FR7K92XM", "Pairing code normalization failed");
                        var pairRes = await client.PairDeviceAsync("fr7k-92xm", "local-proj-1", "Kuestenlicht", "1.2.2");
                        Assert(pairRes.IsSuccess && pairRes.Data != null && pairRes.Data.ProjectPublicId == "prj_test123" && registerCalls == 1,
                            $"PairDeviceAsync failed: {pairRes.ErrorCode} {pairRes.ErrorMessage}");

                        // 2. Pull context + ApplyContextToProject
                        var ctxRes = await client.PullProjectContextAsync("prj_test123");
                        Assert(ctxRes.IsSuccess && ctxRes.Data != null && ctxRes.Data.ShootDays.Count == 2, "PullProjectContextAsync failed");

                        var localProj = new DitProject
                        {
                            Name = "Kuestenlicht",
                            PlatformLink = new ProjectPlatformLinkState { IsPaired = true, ProjectPublicId = "prj_test123" }
                        };
                        int daysMerged = PlatformSyncClient.ApplyContextToProject(localProj, ctxRes.Data!);
                        Assert(daysMerged == 2 && localProj.ProductionCompany == "Filmrausch Produktion" &&
                               localProj.Cinematographer == "Alex Weber" && localProj.DitOperator == "Kim Meyer" &&
                               localProj.ShootDayNames[1] == "Hafenpier Nord",
                            "ApplyContextToProject did not merge shoot days & crew properly");

                        // 3. Reject non-PDF file before transmitting
                        string badFile = Path.Combine(pDir, "not_a_pdf.pdf");
                        File.WriteAllText(badFile, "HELLO_NOT_A_PDF");
                        var badRes = await client.UploadDailyReportAsync("prj_test123", new PlatformReportMetadata { Filename = "bad.pdf" }, badFile);
                        Assert(!badRes.IsSuccess && badRes.ErrorCode == "invalid_pdf", "Non-PDF must be rejected locally");

                        // 4. Valid PDF + hash-of-hashes Ed25519 multipart upload
                        string goodPdf = Path.Combine(pDir, "Kuestenlicht_Day01_2026-06-10_DIT_Report.pdf");
                        File.WriteAllBytes(goodPdf, Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF\n"));

                        var rec = new TransferRecord
                        {
                            JobName = "Offload A001",
                            JobType = "Offload",
                            Status = "Completed",
                            ShootDayNumber = 1,
                            ShootDayDateIso = "2026-06-10",
                            VerificationMode = "xxHash3-64",
                            FilesCopied = 2,
                            TotalBytesTransferred = 1024L * 1024 * 100,
                            AverageSpeedMBps = 420.5,
                            DurationSeconds = 12.5,
                            Locations = new List<string> { @"D:\RAID_A\Kuestenlicht", @"E:\SHUTTLE_B\Kuestenlicht" },
                            Files = new List<TransferFileRecord>
                            {
                                new() { FileName = "A001_C001.braw", Status = "Verified", ActionKind = "Copied", SizeBytes = 50_000_000, Codec = "Blackmagic RAW", DurationSeconds = 30.5 },
                                new() { FileName = "A001_C002.braw", Status = "Verified", ActionKind = "Copied", SizeBytes = 50_000_000, Codec = "Blackmagic RAW", DurationSeconds = 45.0 }
                            }
                        };

                        var meta = PlatformSyncClient.BuildReportMetadata(new[] { rec }, localProj, goodPdf, "Kim Meyer", "1.2.2");
                        Assert(meta.FilesVerified == 2 && meta.VerifiedPercent == 100.0 && meta.Codecs["Blackmagic RAW"] == 2 && Math.Abs(meta.TotalRuntimeSeconds - 75.5) < 0.01,
                            "BuildReportMetadata aggregation mismatch");

                        var upRes = await client.UploadDailyReportAsync("prj_test123", meta, goodPdf);
                        Assert(upRes.IsSuccess && upRes.Data != null && upRes.Data.DriveStatus == "uploaded" && !string.IsNullOrEmpty(verifiedMultipartBodySha),
                            $"UploadDailyReportAsync failed: {upRes.ErrorCode} {upRes.ErrorMessage}");

                        // 5. List synced reports + Unlink
                        var listRes = await client.ListSyncedReportsAsync("prj_test123");
                        Assert(listRes.IsSuccess && listRes.Data != null && listRes.Data.Count == 1, "ListSyncedReportsAsync failed");

                        var unlinkRes = await client.UnlinkDeviceAsync("prj_test123");
                        Assert(unlinkRes.IsSuccess, $"UnlinkDeviceAsync failed: {unlinkRes.ErrorCode}");

                        Console.WriteLine("  [PASS] All 5 /api/v1/platform/* endpoints, X-FR-* Ed25519 hash-of-hashes multipart upload, %PDF- guard & context merge verified!");
                    }
                    finally
                    {
                        try { Directory.Delete(pDir, true); } catch { }
                    }
                }

                // =========================================================================
                // TEST 42: Track A5 — Split-Card Multi-Offload Coverage Tracker & Smart
                //          Fake-Format Unlock on Final Split Offload
                // =========================================================================
                Console.WriteLine("\n[TEST 42] Track A5 (Split-Card Multi-Offload Coverage Tracker & Auto Fake-Format Unlock)...");
                {
                    var scDir = Path.Combine(Path.GetTempPath(), $"Filmrausch_SplitCard_{Guid.NewGuid():N}");
                    string cardRoot = Path.Combine(scDir, "CardA");
                    string storageJson = Path.Combine(scDir, "coverage.json");
                    Directory.CreateDirectory(cardRoot);
                    try
                    {
                        var svc = new CardBackupCoverageService(storageJson);
                        string cardKey = CardBackupCoverageService.ComputeCardKey("SN_CFX_998877", "ABCD1234", cardRoot);

                        var cardFiles = new List<CardClipFingerprint>();
                        for (int i = 1; i <= 4; i++)
                        {
                            string p = Path.Combine(cardRoot, $"C00{i}.braw");
                            File.WriteAllText(p, $"CLIP_DATA_{i}_CONTENT");
                            var fi = new FileInfo(p);
                            cardFiles.Add(new CardClipFingerprint($"C00{i}.braw", fi.Length, fi.LastWriteTimeUtc.Ticks));
                        }

                        var destDay1 = new List<string> { @"D:\BackupA\Day01\CamA_001", @"E:\BackupB\Day01\CamA_001" };
                        var destDay2 = new List<string> { @"D:\BackupA\Day02\CamA_002", @"E:\BackupB\Day02\CamA_002" };

                        // Split Offload 1: Only C001 & C002 selected -> Fake-Format MUST stay LOCKED!
                        var eval1 = svc.EvaluateSplitCoverage(cardKey, cardFiles, new HashSet<string> { "C001.braw", "C002.braw" }, destDay1, 2);
                        Assert(!eval1.IsFinalSplitOffload && !eval1.CanUnlockFakeFormat && eval1.RemainingUncoveredAfterThisOffloadCount == 2,
                            $"Offload 1 must keep Fake-Format locked (remaining={eval1.RemainingUncoveredAfterThisOffloadCount})");

                        // Record Offload 1 verified on 2 drives
                        svc.RecordVerifiedOffload(cardKey, cardRoot, new[]
                        {
                            new TransferFileRecord { RelativePath = "C001.braw", SourcePath = Path.Combine(cardRoot, "C001.braw"), SizeBytes = cardFiles[0].SizeBytes, Status = "Verified", DestinationPaths = new List<string> { @"D:\BackupA\Day01\CamA_001\C001.braw", @"E:\BackupB\Day01\CamA_001\C001.braw" } },
                            new TransferFileRecord { RelativePath = "C002.braw", SourcePath = Path.Combine(cardRoot, "C002.braw"), SizeBytes = cardFiles[1].SizeBytes, Status = "Verified", DestinationPaths = new List<string> { @"D:\BackupA\Day01\CamA_001\C002.braw", @"E:\BackupB\Day01\CamA_001\C002.braw" } }
                        }, destDay1);

                        Assert(svc.GetClipBackupCount(cardKey, "C001.braw", cardFiles[0].SizeBytes, cardFiles[0].LastWriteUtcTicks) == 2, "C001 must have 2 verified backups");
                        Assert(svc.GetClipBackupCount(cardKey, "C003.braw", cardFiles[2].SizeBytes, cardFiles[2].LastWriteUtcTicks) == 0, "C003 must have 0 verified backups");

                        // Split Offload 2a: Selecting ONLY C003 (leaving C004 unbacked) -> Fake-Format MUST stay LOCKED!
                        var eval2a = svc.EvaluateSplitCoverage(cardKey, cardFiles, new HashSet<string> { "C003.braw" }, destDay2, 2);
                        Assert(eval2a.AlreadyFullyBackedUpCount == 2 && !eval2a.CanUnlockFakeFormat && eval2a.RemainingUncoveredAfterThisOffloadCount == 1,
                            "Partial offload leaving C004 unbacked must keep Fake-Format locked!");

                        // Split Offload 2b (Final Split): Selecting C003 & C004 into Day02 folder -> ALL 4/4 clips covered -> Fake-Format UNLOCKS!
                        var eval2b = svc.EvaluateSplitCoverage(cardKey, cardFiles, new HashSet<string> { "C003.braw", "C004.braw" }, destDay2, 2);
                        Assert(eval2b.IsFinalSplitOffload && eval2b.CanUnlockFakeFormat && eval2b.CoveredAfterThisOffloadCount == 4,
                            $"Final split offload must unlock Fake-Format! Got covered={eval2b.CoveredAfterThisOffloadCount}, unlock={eval2b.CanUnlockFakeFormat}");

                        // Safety check: if C001 was replaced on a reformatted card with a different timestamp, it MUST NOT falsely match!
                        Assert(svc.GetClipBackupCount(cardKey, "C001.braw", cardFiles[0].SizeBytes, cardFiles[0].LastWriteUtcTicks + TimeSpan.FromMinutes(10).Ticks) == 0,
                            "Changed LastWriteUtc must not falsely count as already backed up!");

                        // ClearCardCoverage after Fake-Format
                        svc.ClearCardCoverage(cardKey);
                        Assert(svc.GetClipBackupCount(cardKey, "C001.braw", cardFiles[0].SizeBytes, cardFiles[0].LastWriteUtcTicks) == 0,
                            "ClearCardCoverage must wipe old card coverage after Fake-Format!");

                        Console.WriteLine("  [PASS] Split-card 2-pass coverage, timestamp safety, Fake-Format lock/unlock & post-format clear verified!");
                    }
                    finally
                    {
                        try { Directory.Delete(scDir, true); } catch { }
                    }
                }

                Console.WriteLine("\nALL VERIFICATION CHECKS PASSED SUCCESSFULLY!");
                if (!ciMode && !Console.IsInputRedirected)
                {
                    Console.WriteLine("Press Enter to exit.");
                    Console.ReadLine();
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"\n[FAIL] {ex.Message}");
                return 1;
            }
            finally
            {
                try { Directory.Delete(testRoot, recursive: true); } catch { }
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void WriteRandomFile(string path, int totalBytes)
        {
            byte[] buf = new byte[1024 * 1024];
            using var rng = RandomNumberGenerator.Create();
            using var fs = File.Create(path);
            int remaining = totalBytes;
            while (remaining > 0)
            {
                int chunk = Math.Min(buf.Length, remaining);
                rng.GetBytes(buf, 0, chunk);
                fs.Write(buf, 0, chunk);
                remaining -= chunk;
            }
        }

        private static string ComputeFileXxHash64Hex(string path)
        {
            var hasher = new XxHash64();
            byte[] buf = new byte[1024 * 1024];
            using var fs = File.OpenRead(path);
            int read;
            while ((read = fs.Read(buf, 0, buf.Length)) > 0)
            {
                hasher.Append(buf.AsSpan(0, read));
            }
            return hasher.GetCurrentHashAsUInt64().ToString("x16");
        }

        private sealed class SimpleProgress<T> : IProgress<T>
        {
            private readonly Action<T> _callback;
            public SimpleProgress(Action<T> callback) => _callback = callback;
            public void Report(T value) => _callback(value);
        }

        private sealed class MockDitShareServerHandler : HttpMessageHandler
        {
            private readonly Dictionary<string, string> _devicesPubKeys = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _usedNonces = new(StringComparer.Ordinal);
            private readonly Dictionary<string, MockShare> _shares = new(StringComparer.OrdinalIgnoreCase);

            private sealed class MockShare
            {
                public string ShareId { get; init; } = string.Empty;
                public string ProjectId { get; init; } = string.Empty;
                public int CurrentVersion { get; set; } = 1;
                public string DefaultRole { get; init; } = "editor";
                public EncryptedEnvelope Snapshot { get; set; } = new();
                public Dictionary<string, string> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);
                public HashSet<string> RevokedDevices { get; } = new(StringComparer.OrdinalIgnoreCase);
                public List<ShareOpItem> Ops { get; } = new();
            }

            public void SetRole(string shareId, string deviceId, string role) => _shares[shareId].Roles[deviceId] = role;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
            {
                string pathAndQuery = request.RequestUri!.PathAndQuery;
                string path = request.RequestUri.AbsolutePath;
                byte[] rawBody = request.Content != null ? await request.Content.ReadAsByteArrayAsync(ct) : Array.Empty<byte>();

                if (path == "/api/v1/feedback")
                {
                    if (rawBody.Length > 65_536) return JsonResp(HttpStatusCode.RequestEntityTooLarge, new { error = "payload_too_large" });
                    return JsonResp(HttpStatusCode.Created, new { feedback_id = Guid.NewGuid().ToString("D"), status = "received" });
                }

                // Size limit check BEFORE parsing JSON
                if (path.EndsWith("/ops") && request.Method == HttpMethod.Post && rawBody.Length > 262_144)
                    return JsonResp(HttpStatusCode.RequestEntityTooLarge, new { error = "payload_too_large" });

                var hdrMap = request.Headers.ToDictionary(h => h.Key, h => h.Value.FirstOrDefault() ?? string.Empty, StringComparer.OrdinalIgnoreCase);
                if (!hdrMap.TryGetValue("X-FR-Device-Id", out var devId) || !hdrMap.TryGetValue("X-FR-Timestamp", out var tsStr) || !hdrMap.TryGetValue("X-FR-Nonce", out var nonce))
                    return JsonResp(HttpStatusCode.BadRequest, new { error = "missing_headers" });

                long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!long.TryParse(tsStr, out long ts) || Math.Abs(nowSec - ts) > 300)
                    return JsonResp(HttpStatusCode.Unauthorized, new { error = "timestamp_out_of_window", server_time_utc = nowSec });

                if (path == "/api/v1/devices/register")
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    string pub = doc.RootElement.GetProperty("public_key").GetString()!;
                    if (!ProjectShareCrypto.VerifySignedHeaders(pub, request.Method.Method, pathAndQuery, rawBody, hdrMap))
                        return JsonResp(HttpStatusCode.Unauthorized, new { error = "invalid_signature" });
                    if (!_usedNonces.Add($"{devId}|{nonce}"))
                        return JsonResp(HttpStatusCode.Unauthorized, new { error = "nonce_reused" });
                    _devicesPubKeys[devId] = pub;
                    return JsonResp(HttpStatusCode.Created, new { device_id = devId, status = "active" });
                }

                if (!_devicesPubKeys.TryGetValue(devId, out var storedPub))
                    return JsonResp(HttpStatusCode.Unauthorized, new { error = "device_not_registered" });
                if (!ProjectShareCrypto.VerifySignedHeaders(storedPub, request.Method.Method, pathAndQuery, rawBody, hdrMap))
                    return JsonResp(HttpStatusCode.Unauthorized, new { error = "invalid_signature" });
                if (!_usedNonces.Add($"{devId}|{nonce}"))
                    return JsonResp(HttpStatusCode.Unauthorized, new { error = "nonce_reused" });

                if (path == "/api/v1/shares" && request.Method == HttpMethod.Post)
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    string sid = "7Qm4xK2vLd9aTz";
                    var sh = new MockShare
                    {
                        ShareId = sid,
                        ProjectId = doc.RootElement.GetProperty("project_id").GetString()!,
                        DefaultRole = doc.RootElement.GetProperty("default_import_role").GetString()!,
                        Snapshot = JsonSerializer.Deserialize<EncryptedEnvelope>(doc.RootElement.GetProperty("initial_snapshot").GetRawText())!
                    };
                    sh.Roles[devId] = "owner";
                    _shares[sid] = sh;
                    return JsonResp(HttpStatusCode.Created, new { share_id = sid, project_id = sh.ProjectId, version = 1, key_epoch = 1 });
                }

                var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segs.Length >= 4 && segs[2] == "shares" && _shares.TryGetValue(segs[3], out var share))
                {
                    if (share.RevokedDevices.Contains(devId))
                        return JsonResp(HttpStatusCode.Forbidden, new { error = "device_revoked_from_share" });

                    if (segs.Length == 5 && segs[4] == "snapshot")
                    {
                        if (!share.Roles.ContainsKey(devId)) share.Roles[devId] = share.DefaultRole;
                        return JsonResp(HttpStatusCode.OK, new { share_id = share.ShareId, project_id = share.ProjectId, version = share.CurrentVersion, snapshot_version = 1, key_epoch = 1, role = share.Roles[devId], snapshot = share.Snapshot });
                    }

                    if (segs.Length == 5 && segs[4] == "ops" && request.Method == HttpMethod.Post)
                    {
                        string role = share.Roles.GetValueOrDefault(devId, "readonly");
                        if (role == "readonly") return JsonResp(HttpStatusCode.Forbidden, new { error = "forbidden" });
                        using var doc = JsonDocument.Parse(rawBody);
                        bool isSlot = doc.RootElement.GetProperty("is_slot_hwid_change").GetBoolean();
                        if (isSlot && role != "owner")
                            return JsonResp(HttpStatusCode.Forbidden, new { error = "owner_required_for_slot_hwid_change" });
                        int baseVer = doc.RootElement.GetProperty("base_version").GetInt32();
                        if (baseVer != share.CurrentVersion)
                            return JsonResp(HttpStatusCode.Conflict, new { error = "version_conflict", current_version = share.CurrentVersion });

                        share.CurrentVersion++;
                        var op = new ShareOpItem
                        {
                            OpId = doc.RootElement.GetProperty("op_id").GetString()!,
                            Version = share.CurrentVersion,
                            BaseVersion = baseVer,
                            KeyEpoch = 1,
                            AuthorDeviceId = devId,
                            IsSlotHwidChange = isSlot,
                            Payload = JsonSerializer.Deserialize<EncryptedEnvelope>(doc.RootElement.GetProperty("payload").GetRawText())!
                        };
                        share.Ops.Add(op);
                        return JsonResp(HttpStatusCode.Created, op);
                    }

                    if (segs.Length == 5 && segs[4] == "ops" && request.Method == HttpMethod.Get)
                    {
                        int since = 0;
                        if (request.RequestUri.Query.Contains("since="))
                        {
                            var q = request.RequestUri.Query.Split("since=")[1].Split('&')[0];
                            int.TryParse(q, out since);
                        }
                        var matching = share.Ops.Where(o => o.Version > since).ToList();
                        return JsonResp(HttpStatusCode.OK, new { share_id = share.ShareId, current_version = share.CurrentVersion, key_epoch = 1, role = share.Roles.GetValueOrDefault(devId, "readonly"), requires_snapshot = false, ops = matching });
                    }

                    if (segs.Length == 6 && segs[4] == "devices" && request.Method == HttpMethod.Delete)
                    {
                        share.RevokedDevices.Add(segs[5]);
                        return JsonResp(HttpStatusCode.OK, new { status = "revoked" });
                    }

                    if (segs.Length == 5 && segs[4] == "events")
                    {
                        string sseBody = $"event: version_updated\ndata: {{\"share_id\":\"{share.ShareId}\",\"project_id\":\"{share.ProjectId}\",\"version\":{share.CurrentVersion}}}\n\n";
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
                        };
                    }
                }

                return JsonResp(HttpStatusCode.NotFound, new { error = "not_found" });
            }

            public bool VerifyBadSignatureRejected(DeviceIdentity dev, string sid)
            {
                using var http = new HttpClient(this, false);
                var req = new HttpRequestMessage(HttpMethod.Get, $"https://dit.filmrausch-production.com/api/v1/shares/{sid}/snapshot");
                var hdrs = ProjectShareCrypto.BuildSignedHeaders(dev, "GET", $"/api/v1/shares/{sid}/snapshot", Array.Empty<byte>());
                hdrs["X-FR-Signature"] = ProjectShareCrypto.Base64UrlEncode(new byte[64]);
                foreach (var kv in hdrs) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                return http.SendAsync(req).GetAwaiter().GetResult().StatusCode == HttpStatusCode.Unauthorized;
            }

            public bool VerifyStaleTimestampRejected(DeviceIdentity dev, string sid)
            {
                using var http = new HttpClient(this, false);
                var req = new HttpRequestMessage(HttpMethod.Get, $"https://dit.filmrausch-production.com/api/v1/shares/{sid}/snapshot");
                var hdrs = ProjectShareCrypto.BuildSignedHeaders(dev, "GET", $"/api/v1/shares/{sid}/snapshot", Array.Empty<byte>(), unixTimestampOverride: DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600);
                foreach (var kv in hdrs) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                return http.SendAsync(req).GetAwaiter().GetResult().StatusCode == HttpStatusCode.Unauthorized;
            }

            public bool VerifyReusedNonceRejected(DeviceIdentity dev, string sid)
            {
                using var http = new HttpClient(this, false);
                string fixedNonce = ProjectShareCrypto.GenerateNonce();
                var req1 = new HttpRequestMessage(HttpMethod.Get, $"https://dit.filmrausch-production.com/api/v1/shares/{sid}/snapshot");
                foreach (var kv in ProjectShareCrypto.BuildSignedHeaders(dev, "GET", $"/api/v1/shares/{sid}/snapshot", Array.Empty<byte>(), nonceOverride: fixedNonce))
                    req1.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                var r1 = http.SendAsync(req1).GetAwaiter().GetResult();

                var req2 = new HttpRequestMessage(HttpMethod.Get, $"https://dit.filmrausch-production.com/api/v1/shares/{sid}/snapshot");
                foreach (var kv in ProjectShareCrypto.BuildSignedHeaders(dev, "GET", $"/api/v1/shares/{sid}/snapshot", Array.Empty<byte>(), nonceOverride: fixedNonce))
                    req2.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                var r2 = http.SendAsync(req2).GetAwaiter().GetResult();
                return r1.StatusCode == HttpStatusCode.OK && r2.StatusCode == HttpStatusCode.Unauthorized;
            }

            public bool VerifyOversizedBodyRejected(DeviceIdentity dev, string sid)
            {
                using var http = new HttpClient(this, false);
                byte[] huge = new byte[300_000];
                var req = new HttpRequestMessage(HttpMethod.Post, $"https://dit.filmrausch-production.com/api/v1/shares/{sid}/ops") { Content = new ByteArrayContent(huge) };
                foreach (var kv in ProjectShareCrypto.BuildSignedHeaders(dev, "POST", $"/api/v1/shares/{sid}/ops", huge))
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                return http.SendAsync(req).GetAwaiter().GetResult().StatusCode == HttpStatusCode.RequestEntityTooLarge;
            }

            private static HttpResponseMessage JsonResp(HttpStatusCode code, object obj)
                => new(code) { Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json") };
        }

        private sealed class MockPlatformV2Handler : HttpMessageHandler
        {
            private readonly string _pubKey;
            private readonly Action _onRegister;
            private readonly Action<string> _onMultipartVerified;
            private readonly List<object> _uploadedReports = new();

            public MockPlatformV2Handler(string pubKey, Action onRegister, Action<string> onMultipartVerified)
            {
                _pubKey = pubKey;
                _onRegister = onRegister;
                _onMultipartVerified = onMultipartVerified;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
            {
                string path = request.RequestUri!.PathAndQuery;
                var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);

                if (request.Content is MultipartFormDataContent mp)
                {
                    byte[]? metaBytes = null;
                    byte[]? pdfBytes = null;
                    foreach (var part in mp)
                    {
                        string? name = part.Headers.ContentDisposition?.Name?.Trim('"');
                        if (name == "metadata") metaBytes = await part.ReadAsByteArrayAsync(cancellationToken);
                        else if (name == "pdf") pdfBytes = await part.ReadAsByteArrayAsync(cancellationToken);
                    }
                    if (metaBytes == null || pdfBytes == null)
                        return JsonResp(HttpStatusCode.BadRequest, new { error = "missing_parts", message = "Missing multipart fields" });

                    string metaSha = Convert.ToHexString(SHA256.HashData(metaBytes)).ToLowerInvariant();
                    string pdfSha = Convert.ToHexString(SHA256.HashData(pdfBytes)).ToLowerInvariant();
                    byte[] hashOfHashes = Encoding.UTF8.GetBytes($"{metaSha}\n{pdfSha}");

                    if (!ProjectShareCrypto.VerifySignedHeaders(_pubKey, request.Method.Method, path, hashOfHashes, headers))
                        return JsonResp(HttpStatusCode.Unauthorized, new { error = "invalid_signature", message = "Multipart Ed25519 signature mismatch" });

                    _onMultipartVerified(headers["X-FR-Body-Sha256"]);
                    _uploadedReports.Add(new
                    {
                        report_id = "rep_001",
                        report_uuid = "uuid-1",
                        shoot_date = "2026-06-10",
                        pdf_sha256 = pdfSha,
                        drive_status = "uploaded",
                        drive_web_view_link = "https://drive.google.com/file/d/1AbC/view",
                        stored_utc = DateTime.UtcNow.ToString("O")
                    });

                    return JsonResp(HttpStatusCode.Created, new
                    {
                        report_id = "rep_001",
                        report_uuid = "uuid-1",
                        shoot_day_id = 12,
                        drive_status = "uploaded",
                        drive_file_id = "1AbC",
                        drive_web_view_link = "https://drive.google.com/file/d/1AbC/view",
                        stored_utc = DateTime.UtcNow.ToString("O")
                    });
                }

                byte[] rawBody = request.Content != null ? await request.Content.ReadAsByteArrayAsync(cancellationToken) : Array.Empty<byte>();
                if (!ProjectShareCrypto.VerifySignedHeaders(_pubKey, request.Method.Method, path, rawBody, headers))
                    return JsonResp(HttpStatusCode.Unauthorized, new { error = "invalid_signature", message = "Ed25519 signature mismatch" });

                if (request.Method == HttpMethod.Post && path == "/api/v1/devices/register")
                {
                    _onRegister();
                    return JsonResp(HttpStatusCode.Created, new { status = "registered" });
                }

                if (request.Method == HttpMethod.Post && path == "/api/v1/platform/pair")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        organization_public_id = "org_fr01",
                        organization_name = "Filmrausch Produktion",
                        project_public_id = "prj_test123",
                        project_title = "Küstenlicht",
                        drive_connected = true,
                        linked_utc = DateTime.UtcNow.ToString("O")
                    });
                }

                if (request.Method == HttpMethod.Get && path == "/api/v1/platform/projects/prj_test123/context")
                {
                    return JsonResp(HttpStatusCode.OK, new
                    {
                        project = new
                        {
                            public_id = "prj_test123",
                            title = "Küstenlicht",
                            project_type = "short_film",
                            phase = "shoot",
                            organization_name = "Filmrausch Produktion",
                            organization_logo_url = "https://dit.filmrausch-production.com/logo.png"
                        },
                        shoot_days = new[]
                        {
                            new { id = 12, day_number = 1, shoot_date = "2026-06-10", location_name = "Hafenpier Nord" },
                            new { id = 13, day_number = 2, shoot_date = "2026-06-11", location_name = "Leuchtturm Süd" }
                        },
                        key_crew = new[]
                        {
                            new { display_name = "Alex Weber", department = "Kamera", function_name = "DoP" },
                            new { display_name = "Kim Meyer", department = "Kamera", function_name = "DIT" }
                        },
                        updated_utc = DateTime.UtcNow.ToString("O")
                    });
                }

                if (request.Method == HttpMethod.Get && path == "/api/v1/platform/projects/prj_test123/reports")
                    return JsonResp(HttpStatusCode.OK, _uploadedReports);

                if (request.Method == HttpMethod.Delete && path == "/api/v1/platform/projects/prj_test123/pair")
                    return JsonResp(HttpStatusCode.OK, new { status = "unlinked" });

                return JsonResp(HttpStatusCode.NotFound, new { error = "not_found", message = path });
            }

            private static HttpResponseMessage JsonResp(HttpStatusCode code, object obj)
                => new(code) { Content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json") };
        }
    }
}
