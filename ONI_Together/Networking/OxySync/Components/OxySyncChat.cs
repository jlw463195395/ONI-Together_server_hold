using KSerialization;
using ONI_Together;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.UI;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using ONI_Together.DebugTools;
using Shared;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components;

[SkipSaveFileSerialization]
[FixedInterestGroup]
public class OxySyncChat : NetworkBehaviour
{
    public const int MAX_MESSAGE_LENGTH = 256;
    private const int MAX_CHAT_HISTORY = 200;

    public struct PendingMessage
    {
        public string sender;
        public long timestamp;
        public string message;
        public Color color;
    }
    
    public static OxySyncChat? Instance { get; private set; }

    private static List<PendingMessage> _chatHistory = new();
    private List<long> _timestampCache = new ();
    private int _playerJoinedHandle;
    
    public static IReadOnlyList<PendingMessage> ChatHistory => _chatHistory;

    public static void ResetOnLevelLoad()
    {
        _chatHistory.Clear();
    }

    public override void OnSpawn()
    {
        NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(OxySyncChat));
        InterestGroup = -1;
        base.OnSpawn();
        Instance = this;
        
        if (Game.Instance != null)
        {
            _playerJoinedHandle = Game.Instance.Subscribe(MP_HASHES.OnPlayerJoined, OnPlayerJoined);
        }
    }

    //public void Update()
    //{
    //    UnityChatBoxUI.Instance?.Show(MultiplayerSession.InSession);
    //}

    public override void OnCleanUp()
    {
        if (Game.Instance != null)
        {
            Game.Instance.Unsubscribe(ref _playerJoinedHandle);
        }

        if (Instance == this)
            Instance = null;
        base.OnCleanUp();
    }

    private void OnPlayerJoined(object obj)
    {
        if (!isServer) return;

        ulong playerId = Boxed<ulong>.Unbox(obj);
        //SendHistoryToPlayer(playerId);
        //StartCoroutine(DelayedSendChatHistory(playerId));
    }

    public static void AddSystemMessage(string message)
    {
        UnityChatBoxUI.AddSystemMessage(message);
    }

    public void SendMessage(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (text.Length > MAX_MESSAGE_LENGTH)
            text = text[..MAX_MESSAGE_LENGTH];

        ulong playerId = MultiplayerSession.LocalUserID;
        string playerName = Utils.GetLocalPlayerName();
        Color playerColor = CursorManager.Instance.color;
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        AddMessageToChatbox(playerName, text, timestamp, playerColor);
        CallCommand(CmdSendMessage, playerId, playerName, playerColor, text, timestamp);
    }

    [Command]
    public void CmdSendMessage(ulong playerId, string playerName, Color playerColor, string message, long timestamp)
    {
        if (string.IsNullOrEmpty(message)) return;

        ulong authoritativePeer = Shared.Networking.ReceiveContext.ResolveAuthoritativePeer(
            playerId,
            MultiplayerSession.HostUserID,
            MultiplayerSession.IsHost);
        if (ONI_Together.ServerMode.DedicatedCommandHandler.TryHandleHostChatCommand(authoritativePeer, playerName, message))
            return;

        string colorHex = ColorUtility.ToHtmlStringRGB(playerColor);
        string formatted = $"{playerName}: {message}";

        // Add it to the server chat history (bounded for long sessions)
        _chatHistory.Add(new PendingMessage
        {
            sender = playerName,
            timestamp = timestamp,
            message = formatted,
            color = playerColor            
        });
        if (_chatHistory.Count > MAX_CHAT_HISTORY)
            _chatHistory.RemoveAt(0);
        
        CallClientRpc(RpcBroadcastMessage, playerId, playerName, playerColor, message, timestamp);
    }

    [ClientRpc(IncludeHost = true)]
    public void RpcBroadcastMessage(ulong playerId, string playerName, Color playerColor, string message, long timestamp)
    {
        if (playerId == MultiplayerSession.LocalUserID)
            return;

        string senderName = playerName;
        AddMessageToChatbox(senderName, message, timestamp, playerColor);
    }

    private void SendHistoryToPlayer(ulong playerId, int maxMessages = 10)
    {
        if (_chatHistory.Count == 0) return;

        int count = Math.Min(maxMessages, _chatHistory.Count);
        int startIndex = _chatHistory.Count - count;

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write(count);
        for (int i = startIndex; i < _chatHistory.Count; i++)
        {
            var msg = _chatHistory[i];
            writer.Write(Utils.CompressString(msg.sender));
            writer.Write(msg.timestamp);
            writer.Write(Utils.CompressString(msg.message));
            writer.Write(msg.color);
        }

        DebugConsole.Log($"Sending chat history: {count} messages to {playerId}");
        CallTargetRpc(playerId, nameof(TargetRpcReceiveHistory), ms.ToArray());
    }

    [TargetRpc]
    public void TargetRpcReceiveHistory(byte[] data)
    {
        DebugConsole.Log("Chat history: Target RPC triggered!");
        // Really what we should do is add a history list to UnityChatBox and process it after Init
        AddSystemMessage(STRINGS.UI.MP_CHATWINDOW.CHAT_INITIALIZED);

        using var reader = new BinaryReader(new MemoryStream(data));
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            string sender = Utils.DecompressString(reader.ReadString());
            long timestamp = reader.ReadInt64();
            string message = Utils.DecompressString(reader.ReadString());
            Color color = reader.ReadColor();
            AddMessageToChatbox(sender, message, timestamp, color);
        }
    }

    IEnumerator DelayedSendChatHistory(ulong playerId)
    {
        yield return new WaitForSecondsRealtime(3f);
        SendHistoryToPlayer(playerId);
    }
    
    public void AddMessageToChatbox(string sender, string message, long timestamp, Color color)
    {
        // Only add messages to the chatbox if they don't already exist. Protects against retransmissions duplicating messages
        if (!_timestampCache.Contains(timestamp))
        {
            var chatUi = UnityChatBoxUI.Instance;
            if (chatUi == null)
                return;
            string timestampString = DateTimeOffset.FromUnixTimeMilliseconds(timestamp).DateTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            chatUi.SendNewChatMessage(sender, timestampString, message, color);
            _timestampCache.Add(timestamp);
            if (_timestampCache.Count > MAX_CHAT_HISTORY)
                _timestampCache.RemoveAt(0);
        }
    }

    public void RequestChatHistory()
    {
        CallCommand(CmdRequestChatHistory, MultiplayerSession.LocalUserID);
    }
    
    [Command]
    public void CmdRequestChatHistory(ulong playerId)
    {
        SendHistoryToPlayer(playerId);
    }
}
