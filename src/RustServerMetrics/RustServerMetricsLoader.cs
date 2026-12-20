using System.Collections.Generic;
using System.Reflection;
#if FERRITE
using Carbon;
using Carbon.Events;
#else
using API.Assembly;
using API.Events;
#endif
using HarmonyLib;

namespace RustServerMetrics;

public class RustServerMetricsLoader : IModulePackage
{
    public static bool __serverStarted = false;
    
    public static Harmony __harmonyInstance;
    
    public static List<Harmony> __modTimeWarningsHarmonyInstances = [];

	public void Awake(System.EventArgs args)
	{
		Carbon.Logger.Log($"[ServerMetrics]: Carbon Community version {typeof(RustServerMetricsLoader).Assembly.GetName().Version} [module]");
	}

	public void OnLoaded(System.EventArgs args)
	{
		if (!Bootstrap.bootstrapInitRun)
			return;

		Carbon.Community.Runtime.Events.Subscribe(CarbonEvent.HookValidatorRefreshed, _ =>
		{
			Carbon.Components.Harmony.PatchAll(Assembly.GetExecutingAssembly());

			MetricsLogger.Initialize();
#if FERRITE
			Community.Runtime.Scheduler.OnLateUpdate += HarmonyPatches.OxideMod_OnFrame_Patch.Prefix;
#endif
		});
	}

	public void OnUnloaded(System.EventArgs args)
	{
		MetricsLogger.IsReady = false;
#if FERRITE
		Community.Runtime.Scheduler.OnLateUpdate -= HarmonyPatches.OxideMod_OnFrame_Patch.Prefix;
#endif

		__harmonyInstance?.UnpatchAll();
		foreach (var instance in __modTimeWarningsHarmonyInstances)
		{
			instance?.UnpatchAll();
		}

		if (MetricsLogger.Instance != null)
		{
			Object.DestroyImmediate(MetricsLogger.Instance);
		}
	}
}
