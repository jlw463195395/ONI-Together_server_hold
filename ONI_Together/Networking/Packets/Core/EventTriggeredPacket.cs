using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Events
{
	/// <summary>
	/// Encodes and resolves runtime-agnostic CLR type names so Moono (.NET 10 System.Private.CoreLib)
	/// and Unity Mono (mscorlib) interoperate seamlessly over the wire without AssemblyQualifiedName mismatches.
	/// </summary>
	internal static class PortableTypeName
	{
		private static readonly ConcurrentDictionary<Type, string> EncodeCache = new ConcurrentDictionary<Type, string>();
		private static readonly ConcurrentDictionary<string, Type> ResolveCache = new ConcurrentDictionary<string, Type>(StringComparer.Ordinal);

		private static readonly Assembly[] PriorityAssemblies = BuildPriorityAssemblies();

		private static Assembly[] BuildPriorityAssemblies()
		{
			var list = new List<Assembly>(6);
			void AddUnique(Assembly asm)
			{
				if (asm != null && !list.Contains(asm))
					list.Add(asm);
			}

			AddUnique(typeof(object).Assembly);                                  // System.Private.CoreLib / mscorlib
			AddUnique(typeof(Game).Assembly);                                    // Assembly-CSharp
			AddUnique(typeof(KMonoBehaviour).Assembly);                          // Assembly-CSharp-firstpass
			AddUnique(typeof(UnityEngine.GameObject).Assembly);                  // UnityEngine.CoreModule
			AddUnique(typeof(EventTriggeredPacket).Assembly);                    // ONI_Together
			AddUnique(typeof(Shared.OxySync.NetworkTransform).Assembly);         // Shared
			return list.ToArray();
		}

		public static string Encode(Type type)
		{
			if (type == null)
				return string.Empty;

			return EncodeCache.GetOrAdd(type, EncodeCore);
		}

		private static string EncodeCore(Type type)
		{
			if (type.IsArray)
			{
				int rank = type.GetArrayRank();
				string suffix = rank == 1 ? "[]" : "[" + new string(',', rank - 1) + "]";
				return Encode(type.GetElementType()) + suffix;
			}

			if (type.IsGenericType && !type.IsGenericTypeDefinition)
			{
				var def = type.GetGenericTypeDefinition();
				var args = type.GetGenericArguments();
				var sb = new StringBuilder();
				sb.Append(def.FullName ?? def.Name);
				sb.Append("[[");
				for (int i = 0; i < args.Length; i++)
				{
					if (i > 0)
						sb.Append("],[");
					sb.Append(Encode(args[i]));
				}
				sb.Append("]]");
				return sb.ToString();
			}

			return type.FullName ?? type.Name;
		}

		public static Type Resolve(string typeName)
		{
			if (string.IsNullOrWhiteSpace(typeName))
				return null;

			return ResolveCache.GetOrAdd(typeName, ResolveCore);
		}

		private static Type ResolveCore(string rawName)
		{
			string trimmed = StripTopLevelAssemblyQualification(rawName.Trim());
			if (string.IsNullOrEmpty(trimmed))
				return null;

			// Handle trailing array rank brackets (e.g. "Foo[]" or "Foo[,]")
			if (trimmed.EndsWith("]", StringComparison.Ordinal) && !trimmed.EndsWith("]]", StringComparison.Ordinal))
			{
				int openIdx = trimmed.LastIndexOf('[');
				if (openIdx > 0)
				{
					bool isArraySuffix = true;
					int rank = 1;
					for (int i = openIdx + 1; i < trimmed.Length - 1; i++)
					{
						if (trimmed[i] == ',')
							rank++;
						else
						{
							isArraySuffix = false;
							break;
						}
					}
					if (isArraySuffix)
					{
						var elem = ResolveCore(trimmed.Substring(0, openIdx));
						if (elem == null)
							return null;
						return rank == 1 ? elem.MakeArrayType() : elem.MakeArrayType(rank);
					}
				}
			}

			// Handle closed generic type "Outer`N[[Arg1],[Arg2]]"
			int genStart = trimmed.IndexOf("[[", StringComparison.Ordinal);
			if (genStart > 0 && trimmed.EndsWith("]]", StringComparison.Ordinal))
			{
				string defName = trimmed.Substring(0, genStart);
				string argsSlice = trimmed.Substring(genStart + 1, trimmed.Length - genStart - 2);
				var argStrings = SplitGenericArguments(argsSlice);
				var defType = ResolveSimple(defName);
				if (defType == null || argStrings.Count == 0)
					return null;

				var resolvedArgs = new Type[argStrings.Count];
				for (int i = 0; i < argStrings.Count; i++)
				{
					var argType = ResolveCore(argStrings[i]);
					if (argType == null)
						return null;
					resolvedArgs[i] = argType;
				}

				try
				{
					return defType.MakeGenericType(resolvedArgs);
				}
				catch
				{
					return null;
				}
			}

			return ResolveSimple(trimmed);
		}

		private static string StripTopLevelAssemblyQualification(string name)
		{
			int depth = 0;
			for (int i = 0; i < name.Length; i++)
			{
				char c = name[i];
				if (c == '[')
					depth++;
				else if (c == ']' && depth > 0)
					depth--;
				else if (c == ',' && depth == 0)
					return name.Substring(0, i).Trim();
			}
			return name;
		}

		private static List<string> SplitGenericArguments(string slice)
		{
			var result = new List<string>();
			int depth = 0;
			int start = -1;
			for (int i = 0; i < slice.Length; i++)
			{
				char c = slice[i];
				if (c == '[')
				{
					if (depth == 0)
						start = i + 1;
					depth++;
				}
				else if (c == ']')
				{
					depth--;
					if (depth == 0 && start >= 0)
					{
						result.Add(slice.Substring(start, i - start));
						start = -1;
					}
				}
			}
			return result;
		}

		private static Type ResolveSimple(string fullName)
		{
			for (int i = 0; i < PriorityAssemblies.Length; i++)
			{
				var t = PriorityAssemblies[i].GetType(fullName, throwOnError: false);
				if (t != null)
					return t;
			}

			var direct = Type.GetType(fullName, throwOnError: false);
			if (direct != null)
				return direct;

			var loaded = AppDomain.CurrentDomain.GetAssemblies();
			for (int i = 0; i < loaded.Length; i++)
			{
				try
				{
					var t = loaded[i].GetType(fullName, throwOnError: false);
					if (t != null)
						return t;
				}
				catch { }
			}

			return AccessTools.TypeByName(fullName);
		}
	}

	public class EventTriggeredPacket : IPacket
	{
		public int NetId;
		public int EventHash;
		public string SerializedData;
		public string DataType;

		public EventTriggeredPacket() { }

		public EventTriggeredPacket(int netId, int eventHash, object data = null)
		{
			using var _ = Profiler.Scope();

			NetId = netId;
			EventHash = eventHash;

			if (data != null)
			{
				SerializedData = SafeSerializer.ToJson(data);
				DataType = PortableTypeName.Encode(data.GetType());
			}
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(NetId);
			writer.Write(EventHash);
			writer.Write(SerializedData ?? string.Empty);
			writer.Write(DataType ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			NetId = reader.ReadInt32();
			EventHash = reader.ReadInt32();
			SerializedData = reader.ReadString();
			DataType = reader.ReadString();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!NetworkIdentityRegistry.TryGet(NetId, out var go))
			{
				DebugConsole.LogWarning($"[EventTriggeredPacket] Could not find entity with NetId {NetId} for event {EventHash}");
				return;
			}

			object deserialized = null;

			if (!string.IsNullOrEmpty(SerializedData) && !string.IsNullOrEmpty(DataType))
			{
				var type = PortableTypeName.Resolve(DataType);
				if (type != null)
				{
					deserialized = SafeSerializer.FromJson(SerializedData, type);
				}
				else
				{
					DebugConsole.LogWarning($"[EventTriggeredPacket] Failed to resolve type '{DataType}' for event {EventHash}");
				}
			}

			go.Trigger(EventHash, deserialized);
		}
	}
}
