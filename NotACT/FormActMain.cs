using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Forms;
using Advanced_Combat_Tracker.Resources;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIV_ACT_Plugin.Logfile;
using static System.ComponentModel.DesignerSerializationVisibility;

namespace Advanced_Combat_Tracker;

public partial class FormActMain : Form, ISynchronizeInvoke {
	public delegate DateTime DateTimeLogParser(string logLine);

	public delegate void TextToSpeechDelegate(string text);

	public static bool PluginInitialized;
	private readonly ConcurrentQueue<MasterSwing> afterActionsQueue = new();
	private readonly Channel<LogLineEventArgs> logLineChannel =
		Channel.CreateUnbounded<LogLineEventArgs>(new UnboundedChannelOptions {
			SingleReader = true,
			SingleWriter = false
		});
	private readonly CancellationTokenSource logLineCts = new();
	private readonly ReaderWriterLockSlim lastKnownLock = new(LockRecursionPolicy.SupportsRecursion);
	public dynamic DalamudPlugin;
	public DateTimeLogParser? GetDateTimeFromLog;
	private volatile bool inCombat;
	private long lastKnownTicks;
	private DateTime lastKnownTime;
	private HistoryRecord? lastZoneRecord;
	public string? LocalPlayerName;
	private StreamWriter? outputWriter, outputWriterAct, outputWriterTrn;
	public IFramework PluginFramework;
	internal volatile bool refreshTree;
	private FileStream? stream, streamAct, streamTrn;
	private int _logWriterRunning;

	public FormActMain(IDalamudPlugin plugin, IPluginLog pluginLog, IFramework framework) {
		PluginLog = pluginLog;
		DalamudPlugin = plugin;
		PluginFramework = framework;
		// InitializeComponent();
		AppDataFolder = new DirectoryInfo(DalamudPlugin.PluginConfigDirectory);
		// ActGlobals.ActLocalization.Init();
		// ActGlobals.ActLocalization.AddPrebuild();
		NotActMainFormatter.SetupEnvironment();
		LastKnownTime = DateTime.Now;
		_ = ConsumeLogLinesAsync();
	}

	public IPluginLog PluginLog { get; }

	[DesignerSerializationVisibility(Hidden)]
	public bool ReadThreadLock { get; set; }
	[DesignerSerializationVisibility(Hidden)]
	public bool WriteLogFile { get; set; } = true;
	[DesignerSerializationVisibility(Hidden)]
	public bool WriteActLogFile { get; set; } = true;
	[DesignerSerializationVisibility(Hidden)]
	public bool WriteTrnLogFile { get; set; } = true;
	[DesignerSerializationVisibility(Hidden)]
	public bool DisableWritingPvpLogFile { get; set; }
	[DesignerSerializationVisibility(Hidden)]
	public int GlobalTimeSorter { get; set; }
	[DesignerSerializationVisibility(Hidden)]
	public List<ZoneData> ZoneList { get; set; } = [];
	[DesignerSerializationVisibility(Hidden)]
	public string LogFileFilter { get; set; } = "Network_*.log";
	[DesignerSerializationVisibility(Hidden)]
	public string LogFilePath { get; set; } = string.Empty;
	[DesignerSerializationVisibility(Hidden)]
	public DirectoryInfo AppDataFolder { get; private set; }
	[SuppressMessage("ReSharper", "AutoPropertyCanBeMadeGetOnly.Local")]
	[DesignerSerializationVisibility(Hidden)]
	public ConcurrentQueue<string> LogQueue { get; private set; } = new();
	[SuppressMessage("ReSharper", "AutoPropertyCanBeMadeGetOnly.Local")]
	[DesignerSerializationVisibility(Hidden)]
	public ConcurrentQueue<string> ActLogQueue { get; private set; } = new();
	[SuppressMessage("ReSharper", "AutoPropertyCanBeMadeGetOnly.Local")]
	[DesignerSerializationVisibility(Hidden)]
	public ConcurrentQueue<string> TrnLogQueue { get; private set; } = new();
	[DesignerSerializationVisibility(Hidden)]
	public string CurrentZone { get; set; } = string.Empty;
	[DesignerSerializationVisibility(Hidden)]
	public FFXIV_ACT_Plugin.FFXIV_ACT_Plugin FfxivPlugin { get; set; } = null!;
	[DesignerSerializationVisibility(Hidden)]
	public dynamic OverlayPluginContainer { get; set; } = null!;
	[DesignerSerializationVisibility(Hidden)]
	public dynamic TriggernometryPlugin { get; set; } = null!;
	[DesignerSerializationVisibility(Hidden)]
	public dynamic PostNamazuPlugin { get; set; } = null!;
	[DesignerSerializationVisibility(Hidden)]
	public DateTime LastHostileTime { get; private set; }
	public object AfterCombatActionDataLock => ActGlobals.ActionDataLock;
	[DesignerSerializationVisibility(Hidden)]
	public Regex? ZoneChangeRegex { get; set; }
	[DesignerSerializationVisibility(Hidden)]
	public bool LogPathHasCharName { get; set; }
	[DesignerSerializationVisibility(Hidden)]
	public bool InCombat {
		get => inCombat;
		set => inCombat = value;
	}
	[DesignerSerializationVisibility(Hidden)]
	public int TimeStampLen { get; set; }
	[DesignerSerializationVisibility(Hidden)]
	public DateTime LastKnownTime {
		get {
			lastKnownLock.EnterReadLock();
			try {
				return lastKnownTime;
			} finally {
				lastKnownLock.ExitReadLock();
			}
		}
		set {
			if (value == DateTime.MinValue)
				return;
			lastKnownLock.EnterWriteLock();
			try {
				lastKnownTime = value;
				lastKnownTicks = Environment.TickCount64;
			} finally {
				lastKnownLock.ExitWriteLock();
			}
		}
	}
	public DateTime LastEstimatedTime {
		get {
			lastKnownLock.EnterReadLock();
			try {
				return lastKnownTime.AddMilliseconds(Environment.TickCount64 - lastKnownTicks);
			} finally {
				lastKnownLock.ExitReadLock();
			}
		}
	}
	[DesignerSerializationVisibility(Hidden)]
	public ZoneData? ActiveZone { get; set; }
	public new object? Invoke(Delegate method, object?[]? args) => method.DynamicInvoke(args);
	public new IAsyncResult BeginInvoke(Delegate method, object?[]? args) => Task.FromResult(Invoke(method, args));
	public new object? EndInvoke(IAsyncResult result) => ((Task<object?>)result).Result;
	public new void Invoke(Action method) => _ = Invoke(method, null);
	public new object? Invoke(Delegate method) => Invoke(method, null);
	public event LogLineEventDelegate? BeforeLogLineRead;
	public event LogLineEventDelegate? OnLogLineRead;
	[SuppressMessage("Performance", "CS0067")]
	public event LogFileChangedDelegate? LogFileChanged;
	public event CombatActionDelegate? AfterCombatAction;
	public event TextToSpeechDelegate? TextToSpeech;

	[SuppressMessage("Performance", "CA1822")]
	public void ValidateLists() {
	}

	[SuppressMessage("Performance", "CA1822")]
	public void ValidateTableSetup() {
	}

	[SuppressMessage("Performance", "CA1822")]
	public void OpenLog(bool GetCurrentZone, bool GetCharNameFromFile) {
	}

	public void WriteExceptionLog(Exception ex, string MoreInfo) =>
		PluginLog.Error(ex, $"[NotAct] {MoreInfo}");

	public void ParseRawLogLine(string logLine) {
		if (WriteLogFile && !DisableWritingPvpLogFile) LogQueue.Enqueue(logLine);
		if (BeforeLogLineRead == null || GetDateTimeFromLog == null) return;
		var parsedLogTime = GetDateTimeFromLog(logLine);
		var logLineEventArgs = new LogLineEventArgs(logLine, 0, LastKnownTime = parsedLogTime, CurrentZone, inCombat, "Plugin");
		BeforeLogLineRead(false, logLineEventArgs);
		if (WriteLogFile && WriteActLogFile)
			ActLogQueue.Enqueue(logLineEventArgs.logLine);
		_ = logLineChannel.Writer.TryWrite(new LogLineEventArgs(logLineEventArgs.logLine, logLineEventArgs.detectedType,
			parsedLogTime, CurrentZone, inCombat, "Plugin"));
	}

	public void FakeOnLogLineRead(string s) => OnLogLineRead?.Invoke(false,
		new LogLineEventArgs(s, 0, DateTime.Now, CurrentZone, inCombat, "Plugin"));

	public void TTS(string message) => TextToSpeech?.Invoke(message);

	public void ChangeZone(string ZoneName) {
		lastZoneRecord?.EndTime = LastKnownTime;
		CurrentZone = ZoneName;
		if (lastZoneRecord == null) {
			//first run after parser init
			PluginFramework.Update += LogReader;
			PluginFramework.Update += LogWriter;
			PluginFramework.Update += ThreadAfterCombatAction;
		}
		lastZoneRecord = new HistoryRecord(0, LastKnownTime, LastKnownTime.AddDays(1), CurrentZone,
			ActGlobals.charName);
		ActiveZone ??= new ZoneData(LastKnownTime, CurrentZone, true, false, false);
	}

	public void ActCommands(string commandText) {
		if (commandText != "end") return;
		if (inCombat) EndCombat(true);
	}

	public void EndCombat(bool export) {
		if (inCombat) inCombat = false;
        // No encounter yet (e.g. a wipe line before anything was parsed): nothing to end.
        if (ActiveZone?.ActiveEncounter?.Active == true)
        {
		if (ActiveZone.PopulateAll)
			ActiveZone.Items[0].EndCombat(false);
		ActiveZone.ActiveEncounter.EndCombat(true);
	}

	[SuppressMessage("Performance", "CA1822")]
	public bool SelectiveListGetSelected(string Player) =>
		// var key = Player.ToUpper();
		// return ActGlobals.selectiveList.ContainsKey(key) && ActGlobals.selectiveList[key];
		false;

	public bool SetEncounter(DateTime Time, string Attacker, string Victim) {
		// Check if not already in combat
		if (!inCombat && lastZoneRecord != null && ActiveZone != null) {
			// Check if a new zone or session has started
			if (lastZoneRecord.Label != ActiveZone.ZoneName || CurrentZone != ActiveZone.ZoneName ||
			    lastZoneRecord.StartTime != ActiveZone.StartTime) {
				// Look for the last active zone
				var zoneFound = false;
				foreach (var zone in ZoneList.Where(zone => zone.StartTime == lastZoneRecord.StartTime && lastZoneRecord.Label == zone.ZoneName)) {
					// Found the active zone
					zoneFound = true;
					ActiveZone = zone;
					break;
				}
				// If the last active zone is not found, create a new zone
				if (!zoneFound) {
					var start = lastZoneRecord.Label != CurrentZone ? Time : lastZoneRecord.StartTime;
					ActiveZone = new ZoneData(start, CurrentZone, true, false, false);
					// Insert the new zone into the list of zones
					var index = ZoneList.Count;
					for (var i = 1; i < ZoneList.Count; i++) {
						if (ZoneList[i].StartTime > Time) {
							index = i;
							break;
						}
					}
					ZoneList.Insert(index, ActiveZone);
				}
			}
			// Set the active encounter
			ActiveZone.Items.Add(ActiveZone.ActiveEncounter = new EncounterData(ActGlobals.charName, CurrentZone, ActiveZone));
			// lastSetEncounter = LastKnownTime;
		}
		// Check if the encounter is selective
		if (ActiveZone != null && ActiveZone.ActiveEncounter.GetIsSelective()) {
			if (SelectiveListGetSelected(Attacker) || SelectiveListGetSelected(Victim)) {
				// The encounter is selective and either the attacker or the victim is selected
				refreshTree = true;
				LastHostileTime = Time;
				inCombat = true;
				return true;
			}
			// The encounter is selective and neither the attacker nor the victim is selected
			return false;
		}
		// The encounter is not selective
		refreshTree = true;
		LastHostileTime = Time;
		inCombat = true;
		return true;
	}

	public void AddCombatAction(MasterSwing Action) {
		if (!ActGlobals.oFormActMain.InCombat)
			throw new InvalidOperationException("Do not add combat actions while ActGlobals.oFormActMain.InCombat is false");
		if (string.IsNullOrWhiteSpace(Action.Special) || Action.Special == "hit" || Action.Special == "hits")
			Action.special = "specialAttackTerm-none";
		Action.attacker = Action.Attacker.Trim();
		Action.victim = Action.Victim.Trim();
		Action.attackType = Action.AttackType.Trim();
		var combatActionEventArgs = new CombatActionEventArgs(Action);
		Action.swingType = combatActionEventArgs.swingType;
		Action.critical = combatActionEventArgs.critical;
		Action.special = string.Intern(combatActionEventArgs.special);
		Action.damage = combatActionEventArgs.damage;
		Action.time = combatActionEventArgs.time;
		Action.timeSorter = combatActionEventArgs.timeSorter;
		Action.attackType = string.Intern(combatActionEventArgs.theAttackType);
		Action.attacker = string.Intern(combatActionEventArgs.attacker);
		Action.damageType = string.Intern(combatActionEventArgs.theDamageType);
		Action.victim = string.Intern(combatActionEventArgs.victim);
		afterActionsQueue.Enqueue(Action);
	}

	private void LogWriter(IFramework __) {
		if (Interlocked.CompareExchange(ref _logWriterRunning, 1, 0) != 0) return;
		_ = Task.Run(async () => {
			try {
				await WriteLogQueuesAsync().ConfigureAwait(false);
			} catch (ObjectDisposedException) {
			} catch (Exception ex) {
				WriteExceptionLog(ex, "LogWriter failed");
			} finally {
				Interlocked.Exchange(ref _logWriterRunning, 0);
			}
		});
	}

	private async Task WriteLogQueuesAsync() {
		if (!WriteLogFile || DisableWritingPvpLogFile) return;
		{
			stream ??= new FileStream(LogFilePath, FileMode.Append, FileAccess.Write,
				FileShare.ReadWrite, 64 * 1024, true);
			outputWriter ??= new StreamWriter(stream);
			await DrainQueueAsync(LogQueue, outputWriter).ConfigureAwait(false);
		}
		if (WriteActLogFile) {
			streamAct ??= new FileStream(LogFilePath + ".actxt", FileMode.Append, FileAccess.Write,
				FileShare.ReadWrite, 64 * 1024, true);
			outputWriterAct ??= new StreamWriter(streamAct);
			await DrainQueueAsync(ActLogQueue, outputWriterAct).ConfigureAwait(false);
		}
		if (WriteTrnLogFile) {
			streamTrn ??= new FileStream(LogFilePath + ".trnxt", FileMode.Append, FileAccess.Write,
				FileShare.ReadWrite, 64 * 1024, true);
			outputWriterTrn ??= new StreamWriter(streamTrn);
			await DrainQueueAsync(TrnLogQueue, outputWriterTrn).ConfigureAwait(false);
		}
	}

	private static async Task DrainQueueAsync(ConcurrentQueue<string> queue, StreamWriter writer) {
		if (queue.IsEmpty) return;
		var sb = new StringBuilder(64 * 1024);
		while (sb.Length < 64 * 1024 && queue.TryDequeue(out var line))
			sb.AppendLine(line);
		if (sb.Length == 0) return;
		await writer.WriteAsync(sb).ConfigureAwait(false);
		await writer.FlushAsync().ConfigureAwait(false);
	}

	private static readonly Queue<string> TempLogRead = [];

	private void LogReader(IFramework _) {
		var logOutput = (LogOutput)FfxivPlugin._dataCollection._logOutput;
		lock (logOutput._LogQueueLock)
			while (logOutput._LogQueue.TryDequeue(out var line))
				TempLogRead.Enqueue(line);
		// ReSharper disable once InconsistentlySynchronizedField
		while (TempLogRead.TryDequeue(out var line)) ParseRawLogLine(line);
	}

	private async Task ConsumeLogLinesAsync() {
		try {
			await foreach (var item in logLineChannel.Reader.ReadAllAsync(logLineCts.Token).ConfigureAwait(false)) {
				try {
					OnLogLineRead?.Invoke(false, item);
				} catch (Exception ex) {
					WriteExceptionLog(ex, "OnLogLineRead handler failed");
				}
			}
		} catch (OperationCanceledException) {
			// Immediate shutdown was requested.
		} catch (Exception ex) {
			WriteExceptionLog(ex, "Log line consumer failed");
		} finally {
			logLineCts.Dispose();
		}
	}

	private void ThreadAfterCombatAction(IFramework _) {
		while (afterActionsQueue.TryDequeue(out var masterSwing)) {
			ActiveZone?.AddCombatAction(masterSwing);
			if (AfterCombatAction == null) continue;
			var actionInfo = new CombatActionEventArgs(masterSwing);
			try {
				AfterCombatAction(false, actionInfo);
			} catch (Exception ex2) {
				WriteExceptionLog(ex2, "AddCombatAction->AfterCombatAction event\n");
			}
		}
	}

	[SuppressMessage("Performance", "CA1822")]
	public string CreateDamageString(long Damage, bool UseSuffix, bool UseDecimals) {
		const long trillion = 1000000000000L;
		const long billion = 1000000000;
		const long million = 1000000;
		const long thousand = 1000;
		switch (Damage) {
			case long.MinValue:
				return float.NaN.ToString(CultureInfo.InvariantCulture);
			case long.MaxValue:
				return float.PositiveInfinity.ToString(CultureInfo.InvariantCulture);
			default:
				if (UseSuffix) {
					if (UseDecimals)
						switch (Damage) {
							case >= trillion:
								return $"{Damage / 1E+15:0.00}Q";
							case >= billion:
								return $"{Damage / billion:0.00}B";
							case >= million:
								return $"{Damage / million:0.00}M";
							case >= thousand:
								return $"{Damage / thousand:0.00}K";
						}
					else
						switch (Damage) {
							case >= trillion:
								return $"{Damage / trillion}T";
							case >= billion:
								return $"{Damage / billion}B";
							case >= million:
								return $"{Damage / million}M";
							case >= thousand:
								return $"{Damage / thousand}K";
						}
				}
				return $"{Damage}";
		}
	}

	public void PlaySound(string file) {
		try {
			var snd = new SoundPlayer(file);
			snd.Play();
		} catch (Exception ex) {
			WriteExceptionLog(ex, $"sound file: {file}");
		}
	}

	internal void RemoveFrameworkUpdates() {
		PluginFramework.Update -= ThreadAfterCombatAction;
		PluginFramework.Update -= LogReader;
		PluginFramework.Update -= LogWriter;
		logLineChannel.Writer.TryComplete();
		logLineCts.Cancel();
		var spin = new SpinWait();
		while (Interlocked.CompareExchange(ref _logWriterRunning, 1, 0) != 0) spin.SpinOnce();
		outputWriter?.Dispose();
		outputWriterAct?.Dispose();
		outputWriterTrn?.Dispose();
		stream?.Dispose();
		streamAct?.Dispose();
		streamTrn?.Dispose();
		Interlocked.Exchange(ref _logWriterRunning, 0);
	}
}
