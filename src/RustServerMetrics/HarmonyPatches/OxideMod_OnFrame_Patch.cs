using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Carbon;
using Facepunch;
using HarmonyLib;

// ReSharper disable InconsistentNaming

namespace RustServerMetrics.HarmonyPatches;

[HarmonyPatch]
public static class OxideMod_OnFrame_Patch
{
	const string OxideCore_AssemblyName = "Carbon.Common";
	const string OxideOxideModType_FullName = "Oxide.Core.OxideMod";

	static Assembly _oxideCoreAssembly = null;
	public static float nextTick = 0f;

	[HarmonyPrepare]
	public static bool Prepare()
	{
#if FERRITE
		return false;
#else
		var assemblies = AppDomain.CurrentDomain.GetAssemblies();
		foreach (var assembly in assemblies)
		{
			if (!string.Equals(assembly.GetName().Name, OxideCore_AssemblyName, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			_oxideCoreAssembly = assembly;

			break;
		}

		if (_oxideCoreAssembly == null)
		{
			return false;
		}

		return true;
#endif
	}

	[HarmonyTargetMethods]
	public static IEnumerable<MethodBase> TargetMethods(Harmony harmonyInstance)
	{
		var assemblies = AppDomain.CurrentDomain.GetAssemblies();
		for (int i = 0; i < assemblies.Length; i++)
		{
			var assembly = assemblies[i];
			if (!string.Equals(assembly.GetName().Name, OxideCore_AssemblyName, StringComparison.OrdinalIgnoreCase)) continue;
			_oxideCoreAssembly = assembly;
			break;
		}

		if (_oxideCoreAssembly == null)
			return Array.Empty<MethodBase>();

		var oxideModType = _oxideCoreAssembly.GetType(OxideOxideModType_FullName, false);

		if (oxideModType == null)
			return Array.Empty<MethodBase>();

		var targetMethod = Type.GetType("Carbon.Managers.CarbonProcessor, Carbon")?
			.GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

		if (targetMethod == null)
			return Array.Empty<MethodBase>();

		return [targetMethod];
	}

	[HarmonyPrefix]
	public static void Prefix()
	{
		var time = Engine.Time.time;

		if (nextTick > time)
		{
			return;
		}

		nextTick = time + 1f;

		if (!Community.IsServerInitialized)
		{
			return;
		}

		// Handle Plugins
		{
			var temp = Pool.Get<Dictionary<string, double>>();

#if FERRITE
			foreach (var package in Carbon.Core.ModLoader.Packages)
			{
				foreach (var plugin in package.Plugins)
				{
					temp[plugin.Name] = plugin.TotalHookTime.TotalSeconds;
				}
			}
#else
			foreach (var plugin in Community.Runtime.Plugins.Plugins)
			{
				temp.Add(plugin.Name, plugin.TotalHookTime.TotalSeconds);
			}
#endif

			MetricsLogger.Instance.OnOxidePluginMetrics(temp);

			Pool.FreeUnmanaged(ref temp);
		}

		// Handle Modules
		{
			var temp = Pool.Get<Dictionary<string, double>>();

#if FERRITE
			foreach (var module in Community.Runtime.Modules.All)
			{
				temp[module.Name] = module.TotalHookTime.TotalSeconds;
			}
#else
			foreach (var module in Community.Runtime.ModuleProcessor.Modules)
			{
				temp.Add(module.Name, module.TotalHookTime.TotalSeconds);
			}
#endif

			MetricsLogger.Instance.OnCarbonModuleMetrics(temp);

			Pool.FreeUnmanaged(ref temp);
		}
	}
}
