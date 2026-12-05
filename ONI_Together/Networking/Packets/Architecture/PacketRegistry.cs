using HarmonyLib;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.Networking.Packets.Events;
using ONI_Together.Networking.Packets.Handshake;
using ONI_Together.Networking.Packets.Social;
using ONI_Together.Networking.Packets.Tools;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.Tools.Cancel;
using ONI_Together.Networking.Packets.Tools.Clear;
using ONI_Together.Networking.Packets.Tools.Deconstruct;
using ONI_Together.Networking.Packets.Tools.Dig;
using ONI_Together.Networking.Packets.Tools.Disinfect;
using ONI_Together.Networking.Packets.Tools.Prioritize;
using ONI_Together.Networking.Packets.World;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Architecture
{
	public static class PacketRegistry
	{
		private static readonly Dictionary<int, Type> _PacketTypes = new ();
		private static readonly Dictionary<Type, int> _TypeToId = new ();
		private static readonly Dictionary<int, Func<IPacket>> _Factories = new ();
		private static readonly Dictionary<int, string> _IdToName = new ();

        private static Func<IPacket> CompileFactory(Type packetType)
        {
            try
            {
                var ctor = packetType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (ctor != null)
                {
                    var newExpr = System.Linq.Expressions.Expression.New(ctor);
                    var castExpr = System.Linq.Expressions.Expression.Convert(newExpr, typeof(IPacket));
                    return System.Linq.Expressions.Expression.Lambda<Func<IPacket>>(castExpr).Compile();
                }
            }
            catch
            {
                // Fallback to Activator below
            }
            return () => (IPacket)Activator.CreateInstance(packetType);
        }

        public static bool HasRegisteredPacket(int type)
        {
	        using var _ = Profiler.Scope();

            return _PacketTypes.ContainsKey(type);
        }
		public static bool HasRegisteredPacket(Type type)
		{
			using var _ = Profiler.Scope();

			if (_TypeToId.ContainsKey(type))
				return true;
			return _PacketTypes.ContainsKey(API_Helper.GetHashCode(type));
		}

		private static void Register(Type packageType)
        {
	        using var _ = Profiler.Scope();

            int id = API_Helper.GetHashCode(packageType);
			var IPacketType = typeof(IPacket);
            if(IPacketType.IsAssignableFrom(packageType))
			{
                if (_PacketTypes.ContainsKey(id))
				{
					DebugConsole.LogWarning($"[PacketRegistry] Packet {packageType.Name} was already registered with {id}");
                    return;
                }

				_PacketTypes[id] = packageType;
				_TypeToId[packageType] = id;
				_Factories[id] = CompileFactory(packageType);
				_IdToName[id] = packageType.Name;
				DebugConsole.LogSuccess($"[PacketRegistry] Registered {packageType.Name} => {id}");
			}
			///Inheritance checks will fail for mod api packets, so these get wrapped in a generated type derived from ModApiPacket<T> at runtime
			else if (API_Helper.ValidAsModApiPacket(packageType))
            {
				///gotta register both ids so they can be created from either the wrapped or unwrapped type id
				var wrappedType = API_Helper.CreateModApiPacketType(packageType);
				if (_PacketTypes.ContainsKey(id))
				{
					DebugConsole.LogWarning($"[PacketRegistry] ModAPI Packet {packageType.Name} was already registered with {id}");
					return;
				}
				var factory = CompileFactory(wrappedType);
				_PacketTypes[id] = wrappedType;
				_TypeToId[packageType] = id;
				_Factories[id] = factory;
				_IdToName[id] = packageType.Name;
				var wrappedId = API_Helper.GetHashCode(wrappedType);
				_PacketTypes[wrappedId] = wrappedType;
				_TypeToId[wrappedType] = wrappedId;
				_Factories[wrappedId] = factory;
				_IdToName[wrappedId] = wrappedType.Name;
				DebugConsole.LogSuccess($"[PacketRegistry] Registered from ModAPI: {packageType.Name} => {id} (unwrapped), {wrappedId} (wrapped)");
			}
            else
                throw new InvalidOperationException($"Type {packageType.Name} does not implement IPacket interface");
        }
        public static IPacket Create(int type)
		{
			using var _ = Profiler.Scope();

			if (_Factories.TryGetValue(type, out var factory))
				return factory();

			return _PacketTypes.TryGetValue(type, out var packetType)
					? (IPacket)Activator.CreateInstance(packetType)
					: throw new InvalidOperationException($"No packet registered for type {type}");
		}

        public static string GetPacketName(int id, IPacket packet)
        {
            if (_IdToName.TryGetValue(id, out var name))
                return name;
            return packet?.GetType().Name ?? string.Empty;
        }

        /// <summary>The registered type of a packet id (NetStats names its rows with it).</summary>
        public static bool TryGetPacketType(int id, out Type type) => _PacketTypes.TryGetValue(id, out type);

        public static int GetPacketId(IPacket packet)
        {
	        using var scope = Profiler.Scope();

            var type = packet.GetType();
            if (_TypeToId.TryGetValue(type, out int cachedId))
                return cachedId;

            int id = API_Helper.GetHashCode(type);

			if (!_PacketTypes.TryGetValue(id, out _))
                throw new InvalidOperationException($"Packet type {type.Name} with id {id} is not registered");

            _TypeToId[type] = id;
            return id;
        }

		public static void RegisterDefaults()
		{
			using var _ = Profiler.Scope();

           Shared.Helpers.PacketRegistrationHelper.AutoRegisterPackets(Assembly.GetExecutingAssembly(), (t=>TryRegister(t)), out int count, out var duration);
			DebugConsole.LogSuccess($"[PacketRegistry] Auto-registering {count} packets took {duration.TotalMilliseconds} ms");
		}

		public static int GetRegisteredPacketFingerprint()
		{
			using var _ = Profiler.Scope();

			int[] ids = _PacketTypes.Keys.OrderBy(id => id).ToArray();
			using var ms = new MemoryStream();
			using var writer = new BinaryWriter(ms);
			foreach (int id in ids)
			{
				writer.Write(id);
			}

			using var sha256 = SHA256.Create();
			byte[] hash = sha256.ComputeHash(ms.ToArray());
			return BitConverter.ToInt32(hash, 0);
		}

        public static void TryRegister(Type packetType, string nameOverride = "")
        {
	        using var _ = Profiler.Scope();

            try
            {
                Register(packetType);
            }
            catch (Exception e)
            {
                string name = string.IsNullOrEmpty(nameOverride)
                    ? packetType.Name
                    : nameOverride;

                DebugConsole.LogError($"Failed to register {name}: {e}");
            }
        }
    }
}
