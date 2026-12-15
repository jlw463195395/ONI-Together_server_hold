
using Steamworks;

namespace ONI_Together
{
	internal class STRINGS
	{
		public class UI
		{
			public class CONFIGURATION
			{
				public class HEADERS
				{
					public static LocString A_HOST_SETTINGS = "Host Settings";
					public static LocString B_CLIENT_SETTINGS = "Client Settings";
					public static LocString C_NETWORK_SETTINGS = "General Network Settings";
                    public static LocString D_CURSOR_SETTINGS = "Cursor Settings";
					public static LocString E_MISC_SETTINGS = "Misc Settings";

					// Additional lobby options header
                    public static LocString SERVER_SETTINGS = "Server Settings";
					public static LocString A_SERVER_MODE = "Server Mode & Shared Universe";
                }

                public class TITLES
                {
                    public class HOST_SETTINGS
                    {
                        public static LocString MAX_MESSAGES_PER_POLL = "Max Messages Per Poll";
						public static LocString SAVE_FILE_TRANSFER_CHUNK = "Save Chunk Size (KB)";

						public class SERVER_SETTINGS
						{
							public static LocString HARD_SYNC_CYCLE_INTERVAL = "Hard Sync Interval (Cycles)";
							public static LocString TIMEOUT_SECONDS = "Connection Timeout (seconds)";
							public static LocString PAUSE_SIM_ON_PLAYER_DISCONNECT = "Pause Simulation On Player Disconnect";
							public static LocString SERVER_TICK_RATE = "Server Tick Rate";
						}
                    }

                    public class CLIENT_SETTINGS
                    {
                        public static LocString MAX_MESSAGES_PER_POLL = "Max Messages Per Poll";
                        public static LocString TIMEOUT_SECONDS = "Connection Timeout (seconds)";
                    }

					public class NETWORK_SETTINGS
					{
						public static LocString ENABLE_PACKET_QUEUE = "Enable Packet Queue";
						public static LocString MAX_PACKETS_PER_SECOND = "Max Packets Per Second";
                        public static LocString BYPASS_PROTOCOL_CHECKS = "Bypass Protocol Checks";
                    }

                    public class CURSOR_SETTINGS
                    {
						public static LocString RANDOM_COLOR = "Use Random Color";
						public static LocString CURSOR_COLOR = "Cursor Color";
                    }

                    public class MISC_SETTINGS
                    {
                        public static LocString PUFT_LOADINGSCREEN = "Use Puft Loading Icon";
                        public static LocString LOADINGSCREEN_COLOR = "Use Custom Loading Screen Color";
                        public static LocString USE_DISCORD_RICH_PRESENCE = "Use Discord Rich Presence";
                        public static LocString USE_STEAM_RICH_PRESENCE = "Use Steam Rich Presence";
                    }

                    public class LAN_SETTINGS
                    {
                        public static LocString LAN_TRANSPORT = "Lan Transport";
                        public static LocString LAN_DISPLAY_NAME = "Display Name";
                    }

					public class SERVER_MODE
					{
						public static LocString DEDICATED_SERVER = "Dedicated Server (Host Does Not Play)";
						public static LocString PAUSE_WHILE_EMPTY = "Pause While Nobody Is Connected";
						public static LocString RESUME_WHEN_ALL_READY = "Resume When Every Player Is Ready";
						public static LocString PER_WORLD_IMMIGRATION = "One Printing Pod Timer Per Home";
						public static LocString STORY_TRAITS = "Story Traits Of New Universes";
						public static LocString COMMAND_PIPELINE = "Confirmed Player Actions (Command Pipeline)";
						public static LocString CELL_INTEREST_SYNC = "Per-Player Cell Sync (High Tick)";
						public static LocString DUPE_WORLD_INTEREST = "Lower Rate For Duplicants On Other Worlds";
						public static LocString CELL_RESYNC = "Chunk Repair (Cell Resync)";
						public static LocString STORAGE_RECONCILE = "Storage Contents From The Host";
						public static LocString ROCKET_SYNC = "Rocket Sync";
						public static LocString QUICK_SL_INTERVAL = "Quick SL Auto-Checkpoint Interval";
						public static LocString QUICK_SL_MAX_COUNT = "Quick SL Rolling Auto Checkpoints";
					}
                }

                public class TOOLTIPS
                {
                    public class HOST_SETTINGS
                    {
                        public static LocString MAX_MESSAGES_PER_POLL = "STEAMWORKS ONLY:\nMaximum number of incoming Steam networking messages processed per poll tick on the server.\nHigher values reduce latency spikes under heavy traffic but may increase CPU usage per frame.\nLower values improve frame stability but can increase message backlog and delay processing during bursts.\n\nRecommended range: 32–128 (default: 128)";
						public static LocString SAVE_FILE_TRANSFER_CHUNK = "Size (in kilobytes) of each data chunk used when transferring save files over the network.\nSmaller values reduce bandwidth spikes and improve reliability on unstable connections but increase transfer time due to more packets.\nLarger values speed up transfers but may cause higher bandwidth bursts or fragmentation.\n\nRecommended range: 16–256 KB (default: 256 KB).";

                        public class SERVER_SETTINGS
                        {
                            public static LocString HARD_SYNC_CYCLE_INTERVAL = "How often the host automatically performs a hard sync, measured in cycles.\n0 disables automatic hard syncs, 1 means every cycle, and 3 means every third cycle.\n\nAny hard sync, including a manual one, resets the countdown.\nAutomatic hard syncs do not use up your one manual hard sync per cycle.";
                            public static LocString TIMEOUT_SECONDS = "How long the server waits (in seconds) for a response from a connecting or loading client before timing out.\nIncrease this if your friends take a long time to load into the game.\n\nMinimum: 30. (default: 30)";
                            public static LocString PAUSE_SIM_ON_PLAYER_DISCONNECT = "Automatically pauses the simulation when a player disconnects from the server.";
                            public static LocString SERVER_TICK_RATE = "How many times per second the server processes incoming network messages.\nHigher values reduce latency but increase CPU and bandwidth usage.\n\nRange: 20–128 TPS (default: 60)";
                        }
                    }

                    public class CLIENT_SETTINGS
                    {
						public static LocString MAX_MESSAGES_PER_POLL = "STEAMWORKS ONLY:\nMaximum number of incoming Steam networking messages processed per poll tick on the client.\nHigher values reduce input and state update latency under heavy network load but may increase per-frame CPU usage.\nLower values improve frame stability but can cause message backlog and delayed processing during traffic spikes.\n\nRecommended range: 8–64 (default: 16)";
						public static LocString TIMEOUT_SECONDS = "How long the client waits (in seconds) for a response from the server before timing out.\nIncrease this if you are timing out while trying to connect.\n\nMinimum: 30. (default: 30)";

                    }

                    public class NETWORK_SETTINGS
                    {
                        public static LocString ENABLE_PACKET_QUEUE = "When enabled, outgoing packets are queued and sent at a limited rate per frame to prevent network saturation.\nWhen disabled, all packets are sent immediately without throttling.";
                        public static LocString MAX_PACKETS_PER_SECOND = "Maximum number of packets to send per second per connection when the packet queue is enabled.\nExcess packets are buffered and sent in subsequent frames.\n\nRanges: (500 - 1000)";
                        public static LocString BYPASS_PROTOCOL_CHECKS = "Ignores protocol version, packet registry fingerprint, and mod version mismatches during connection handshake.\n\nUse this only for cross-platform testing between Debug and Release builds.";
                    }

                    public class CURSOR_SETTINGS
                    {
						public static LocString RANDOM_COLOR = "Select a random color for your cursor during online sessions.";
						public static LocString CURSOR_COLOR = "The color of your player cursor for yourself during an online session\n(visible to other players in the session)";
                    }

                    public class MISC_SETTINGS
                    {
						public static LocString PUFT_LOADINGSCREEN = "Override the loading icon with a Puft.";
						public static LocString LOADINGSCREEN_COLOR = "Override the purple background of the loading screen with turquoise.";
						public static LocString USE_DISCORD_RICH_PRESENCE = "Enables Discord Rich Presence integration, showing your current game state (colony name, cycle, asteroid) on your Discord profile.";
						public static LocString USE_STEAM_RICH_PRESENCE = "Shows your colony name, cycle, Duplicant count, role and asteroid as your Steam status, and lets friends join from the Steam friends list.";
                    }

                    public class LAN_SETTINGS
                    {
                        public static LocString LAN_TRANSPORT = "Which network library is used for LAN games.\n\nLiteNetLib is the modern default transport. Other transports can be installed as separate custom transport mods.";
                        public static LocString LAN_DISPLAY_NAME = "The name shown to other players in chat, on your cursor, and in lobby listings.\nUsed by every transport. Leave empty to default to 'Player <id>'.";
                    }

					public class SERVER_MODE
					{
						public static LocString DEDICATED_SERVER = "Shared universe: this game only hosts. It claims no home, and the start world with its first duplicants goes to the first player who claims it.\nTurn it off to play on the host yourself (the host then owns the start world).\n\nThe environment variable ONI_TOGETHER_SERVER=1 forces it on.";
						public static LocString PAUSE_WHILE_EMPTY = "Keep the game paused while no player is connected. Meant for a dedicated server; a host who plays should leave it off.\n\nONI_TOGETHER_SERVER=1 forces it on.";
						public static LocString RESUME_WHEN_ALL_READY = "Give back the mod's own pause (server start, a player joining, a hard sync) once every player is ready.\nOff: the game stays paused and one unpause resumes it. A player's own pause always stays.";
						public static LocString PER_WORLD_IMMIGRATION = "Shared universe: every claimed home's Printing Pod has its own timer and its own printables.\nOff: the game's single timer for every pod. Read when a save loads.\n\nONI_TOGETHER_PER_WORLD_IMMIGRATION=0/1 overrides it.";
						public static LocString STORY_TRAITS = "Story traits of a new shared universe: none (the same seed always gives the same universe), random (five, as a new game picks them), all, or story ids separated by commas.\n\nONI_TOGETHER_STORY_TRAITS overrides it.";
						public static LocString COMMAND_PIPELINE = "Clients send their tool actions and building settings as numbered commands that the host confirms; refused cells are put back and the player gets a message.\nOff: the older unconfirmed packets.\n\nONI_TOGETHER_COMMAND_PIPELINE=0/1 overrides it.";
						public static LocString CELL_INTEREST_SYNC = "Send world cell changes per player: the cells on screen several times a second, the rest of the viewed world and the other worlds less often, within a byte budget per player.\nOff: the older shared scan for everyone. Chunk Repair needs it. Host setting, applies at once.";
						public static LocString DUPE_WORLD_INTEREST = "Players looking at another world receive the host's duplicants as low-rate snapshots instead of full-rate movement, which saves bandwidth.\nOff: every duplicant at full rate to every player. Host setting, applies at once.";
						public static LocString CELL_RESYNC = "The host regularly compares 16x16 chunks of the world each player looks at with that player's copy and resends the chunks that drifted.\nNeeds Per-Player Cell Sync. Host setting, applies at once.";
						public static LocString STORAGE_RECONCILE = "Items stored in buildings (fabricator inputs, construction materials, fridges, tanks) are compared with the host's and corrected; clients no longer create stored items themselves.\nOff: every machine fills its own storages, as before. Host setting, applies to every player at once.";
						public static LocString ROCKET_SYNC = "Rocket assembly, launch, flight, landing, destinations, fog of war, space POIs and crew run on the host only; clients follow the host and their rocket buttons become requests.\nOff: every machine runs its own rockets, as before (rocket interiors stay host-made). Host setting, applies to every player at once.";
						public static LocString QUICK_SL_INTERVAL = "How often the host automatically saves a Quick SL checkpoint (skipping timelapse screenshots, never while paused). Default: every 0.5 cycle (half day).";
						public static LocString QUICK_SL_MAX_COUNT = "Maximum number of automatic Quick SL checkpoints kept on disk (oldest pruned automatically). Manual checkpoints are kept separately.";
					}
                }
            }
			
            public class PROTOCOL
            {
                public static LocString NO_METADATA = "Peer is running a build without protocol metadata.";
                public static LocString PROTOCOL_MISMATCH = "Protocol mismatch. Host={0}, Peer={1}.";
                public static LocString PACKET_REGISTRY_MISMATCH = "Packet registry mismatch. Host={0}, Peer={1}.";
                public static LocString MOD_VERSION_MISMATCH = "Mod version mismatch. Host={0}, Peer={1}.";
                public static LocString INCOMPATIBLE = "Peer is running an incompatible build.";

				public class VALIDATION
				{
					public static LocString TITLE = "Protocol mismatch";
					public static LocString NO_METADATA = "The host is running a build without protocol metadata. Update both peers to the same build.";
					public static LocString REJECTED = "The host rejected this client due to an incompatible network protocol.";
					public static LocString PROTOCOL_MISMATCH = "Host protocol={0}, client protocol={1}.";
                    public static LocString FINGERPRINT_MISMATCH = "Host packet fingerprint={0}, client fingerprint={1}.";
                }
            }

            public class SERVERBROWSER
			{
				public static LocString MULTIPLAYER_SESSION_TITLE = "Multiplayer Session";
				public static LocString LOBBY_CODE = "Lobby Code:";
				public static LocString COPY = "Copy";
				public static LocString COPIED = "Copied!";
				public static LocString CONNECTED_PLAYERS = "Connected Players: {0}";
				public static LocString TITLE = "Public Lobby Browser";


				public class HEADERS
				{
					public static LocString COLONY = "Colony";
					public static LocString HOST = "Host";
					public static LocString PLAYERS = "Players";
					public static LocString CYCLE = "Cycle";
					public static LocString DUPES = "Dupes";
					public static LocString PING = "Ping";
				}

				public static LocString JOIN_BY_CODE = "Join by Code";
				public static LocString BACK = "Back";
				public static LocString LOADING_LOBBIES = "Loading Lobbies...";
				public static LocString NO_PUBLIC_LOBBIES_FOUND = "No public lobbies found. Try hosting your own!";
				public static LocString FOUND_X_LOBBIES = "Found {0} joinable lobby(s)";
				public static LocString JOIN_BUTTON = "Join";
				public static LocString FRIEND_ONLY = "Friends Only";
				public static LocString PASSWORD_REQUIRED = "Password Required";
				public static LocString PASSWORD_INCORRECT = "Incorrect password";
				public static LocString CANCEL = "Cancel";
				public static LocString REFRESH = "Refresh";
				public static LocString SEARCH = "{0} Search...";
			}

			public class MODCOMPATIBILITY
			{
				public class MANAGER
				{
					public static LocString WARNING_MOD_HASH_MISMATCH = "Mod hash mismatch - possible mod order difference";
					public static LocString MISSING_MODS = "{0} missing mods";
					public static LocString EXTRA_MODS = "{0} extra mods";
					public static LocString VERSION_MISMATCHES = "{0} version mismatches";
					public static LocString MOD_INCOMPATIBILITY = "Mod incompatibility: {0}";
				}

				public class COMPATIBILITYDIALOG
				{
					public static LocString HEADER_TITLE = "Mod Compatibility Error";
					public static LocString HEADER_TITLE_ERROR = "Mod Compatibility Error: {0}";
					public static LocString DISABLE_MODS = "DISABLED MODS (enable these):";
					public static LocString MISSING_MODS = "MISSING MODS (install these):";
					public static LocString EXTRA_MODS = "EXTRA MODS (disable these):";
					public static LocString VERSION_MISMATCHES = "VERSION MISMATCHES (update these):";
					public static LocString YOU_HAVE_EXTRA_MODS_ALLOWED = "You have extra mods (this is allowed):";
					public static LocString EXTRA_MODS_YOU_HAVE = "EXTRA MODS (you have these):";
					public static LocString ENSURE_HOST_CONFIG = "Please ensure your mods match the host's configuration.";

					public static LocString BUTTON_INSTALL = "Install";
					public static LocString BUTTON_INSTALL_ALL = "Install All";
					public static LocString BUTTON_VIEW = "View";
					public static LocString BUTTON_UPDATE = "Update";
					public static LocString BUTTON_OK = "Ok";
					public static LocString BUTTON_ENABLE = "Enable";
					public static LocString BUTTON_ENABLE_ALL = "Enable All";
					public static LocString BUTTON_CLOSE = "Close";

					public static LocString INSTRUCTIONS = "Install/disable the required mods, then try connecting again.";
					public static LocString CONNECTION_ALLOWED = "Connection allowed. Your extra mods shouldn't cause issues.";

					public static LocString CONNECTION_ALLOWED_HEADER = "Connection Allowed";

					public static LocString YOU_HAVE_EXTRA_MODS = "You have {0} extra mod(s) that the host doesn't have.";
					public static LocString ALLOWED_SHOULDNT_CAUSE_ISSUES = "This is allowed and shouldn't cause issues.";
					public static LocString YOUR_EXTRA_MODS = "Your extra mods:";
					public static LocString MOD_ENTRY = "• {0}";

					public static LocString MODS_ENABLED_SUCCESSFULLY = "Mods enabled successfully!\nPlease restart the game for changes to take effect.";
					public static LocString ALL_MODS_ENABLED = "All mods have been enabled!";
					public static LocString RESTART = "Close this window to restart the game and apply changes.";
					public static LocString MODS_CHANGED = "Mods have been enabled. Close this window to restart the game.";

					public static LocString INSTALL_DISABLE_RECONNECT = "Install/disable mods, then reconnect.\nPress ESC to close.";
				}

				public class COMPATIBILITYRESULT
				{
					public static LocString APPROVED = "Approved";
					public static LocString APPROVED_EXTRA = "Compatible (client has {0} extra mod(s))";
					public static LocString APPROVED_COMPATIBLE = "Compatible";
					public static LocString REJECT_NOT_A_HOST = "Internal error: not a host";
					public static LocString REJECT_GAME_VERSION_MISMATCH = "Game version mismatch: Host={0}, Client={1}";
					public static LocString COMPATIBILITY_ISCOMPATIBLE = "Compatible: {0}";
					public static LocString COMPATIBILITY_INCOMPATIBLE = "Incompatible: {0} ({1})";
					public static LocString COMPATIBILITY_MISSING = "{0} missing";
					public static LocString COMPATIBILITY_EXTRA = "{0} extra";
					public static LocString COMPATIBILITY_MISMATCH = "{0} version mismatches";
					public static LocString REJECT_VERIFICATION_ERROR = "Verification error: {0}";
				}

			}
			public class HOSTLOBBYCONFIGSCREEN
			{
				public static LocString HOST_LOBBY_SETTINGS = "Host Lobby Settings";
				public static LocString LOBBY_VISIBILITY = "Lobby Visibility:";
				public static LocString LOBBY_VISIBILITY_PUBLIC = "Public";
				public static LocString LOBBY_VISIBILITY_FRIENDSONLY = "Friends Only";
				public static LocString PASSWORD_TITLE = "Password (optional):";
				public static LocString PASSWORD_NOTE = "Leave empty for no password";
				public static LocString CONTINUE = "Continue";
				public static LocString CANCEL = "Cancel";
				public static LocString LOBBY_SIZE = "Lobby Size:";
			}

			public class JOINBYDIALOGMENU
			{
				public static LocString JOIN_BY_CODE = "Join By Code";
				public static LocString ENTER_LOBBY_CODE = "Enter Lobby Code:";
				public static LocString DEFAULT_CODE = "XXXX-XXXX";
				public static LocString PASSWORD_REQUIRED = "Password Required:";
				public static LocString ENTER_PASSWORD = "Enter password";
				public static LocString JOIN = "Join";
				public static LocString CANCEL = "Cancel";

				public static LocString ERR_ENTER_CODE = "Please enter a lobby code";
				public static LocString ERR_INVALID_CODE = "Invalid lobby code format";
				public static LocString ERR_PARSE_CODE_FAILED = "Could not parse lobby code";

				public static LocString CHECKING_LOBBY = "Checking lobby...";
				public static LocString LOBBY_REQUIRES_PASSWORD = "This lobby requires a password";

				public static LocString VALIDATE_ENTER_PASSWORD = "Please enter the password";
				public static LocString VALIDATE_ERR_INCORRECT_PASSWORD = "Incorrect password";

				public static LocString JOINING = "Joining...";
			}

			// Main Menu multiplayer menu
			public class MULTIPLAYERMENU
			{
				public static LocString TITLE = "Multiplayer";
				public static LocString HOST_WORLD = "Host World";
				public static LocString HOST_WORLD_FLAVOR = "Select a save to host";
				public static LocString BROWSE_LOBBIES = "Browse Lobbies";
				public static LocString BROWSE_LOBBIES_FLAVOR = "Find public games to join";
				public static LocString JOIN_BY_CODE = "Join by code";
				public static LocString JOIN_BY_CODE_FLAVOR = "Enter a lobby code";
				public static LocString JOIN_BY_STEAM = "Join via Steam";
				public static LocString JOIN_BY_STEAM_FLAVOR = "Find friends playing";
				public static LocString BACK = "Back";
			}

			public class MAINMENU
			{
				public static LocString JOINGAME = "JOIN GAME";
				public static LocString DISCORD_INFO = "Join ONI Together\non Discord";

				public class MULTIPLAYER
				{
					public static LocString LABEL = "MULTIPLAYER";
				}
			}
			public class PAUSESCREEN
			{
				public class MULTIPLAYER
				{
					public static LocString LABEL = "Multiplayer";
				}

				//maybe add tooltips to these later in some way?
				public class HOSTGAME
				{
					public static LocString LABEL = "Host Game";
					//e.g:
					//public static LocString TOOLTIP = "Host your current game as a multiplayer session";
				}
				public class INVITE
				{
					public static LocString LABEL = "Invite Friends";
				}
				public class DOHARDSYNC
				{
					public static LocString LABEL = "Perform Hard Sync";
				}
				public class HARDSYNCNOTAVAILABLE
				{
					public static LocString LABEL = "Already hard synced this cycle!";
				}
				public class ENDSESSION
				{
					public static LocString LABEL = "End Session";
				}
				public class LEAVESESSION
				{
					public static LocString LABEL = "Leave Session";
				}
			}
			public class MP_CHATWINDOW
			{
				public static LocString CHAT_INITIALIZED = "Chat initialized.";
				public static LocString CHAT_CLIENT_REJECTED = "<color=red>{0} was rejected due to mod incompatibility: {1}</color>";
				public static LocString CHAT_CLIENT_JOINED = "<b>{0}</b> joined the game.";
				public static LocString CHAT_CLIENT_LEFT = "<b>{0}</b> left the game.";
				public static LocString CHAT_CLIENT_FAILED = "<color=red>{0} failed to connect to the server.</color>";

                public static LocString CHAT_SERVER_STARTED = "Started server over <b>{0}</b>";
				public static LocString CHAT_SERVER_STOPPED = "Stopped <b>{0}</b> server";

                public class RESIZE
				{
					public static LocString EXPAND = "Chat (+)";
					public static LocString RETRACT = "Chat (-)";
				}
			}
			public class MP_OVERLAY
			{
				public class HOST
				{
					public static LocString STARTINGHOSTING = "Hosting game...";
					public static LocString SEND_SAVE_FILE = "Sending save file to a client!\nPlease wait...";
                }

				public class CLIENT
				{
					public static LocString DOWNLOADING_GAME = "Downloading world: {0}%";
					public static LocString DEFAULT_LOST_CONNECTION = "";
					public static LocString MENU_LOST_CONNECTION = "Connection to the host was lost!";
                    public static LocString LOST_CONNECTION = "Connection to the host was lost: {0}\n{1}";

					public class STEAMWORKS
					{
						public static LocString HOST_DISCONNECTED = "Host disconnected";
                        public static LocString HOST_DISCONNECTED_DESC = "The host has ended the game or returned to the menu.";

						public static LocString LOCAL_PROBLEM = "Connection lost";
                        public static LocString LOCAL_PROBLEM_DESC = "A network error occurred or the connection timed out.";

                        public static LocString KICKED = "Kicked from server";
                        public static LocString KICKED_DESC = "You were removed from the session.";

                        public static LocString UNKNOWN = "Disconnected";
                        public static LocString UNKNOWN_DESC = "An unknown network error occurred.";
                    }

                    public class LITENETLIB
                    {
                        public static LocString CONNECTION_FAILED = "Connection failed";
                        public static LocString CONNECTION_FAILED_DESC = "Could not establish a connection to the host.";

                        public static LocString CONNECTION_REJECTED = "Connection rejected";
                        public static LocString CONNECTION_REJECTED_DESC = "The host refused the connection.";

                        public static LocString HOST_DISCONNECTED = "Host disconnected";
                        public static LocString HOST_DISCONNECTED_DESC = "The host has closed the game or ended the session.";

                        public static LocString CONNECTION_TIMED_OUT = "Connection timed out";
                        public static LocString CONNECTION_TIMED_OUT_DESC = "Lost connection to the host. No response received.";

                        public static LocString KICKED = "Kicked from server";
                        public static LocString KICKED_DESC = "You were disconnected by the host.";

                        public static LocString UNKNOWN = "Disconnected";
                        public static LocString UNKNOWN_DESC = "Disconnected from host.";
                    }

					public static LocString MISSING_SAVE_FILE = "Downloaded save file not found.";
					public static LocString LOAD_FAILED_TITLE = "Could not join game";
					public static LocString SAVE_LOAD_FAILED = "The host's save could not be loaded. Make sure you and the host are on the same game build.";
					public static LocString CONNECTING_TO_HOST = "Connecting to {0}!";
					public static LocString WAITING_FOR_PLAYER = "Waiting for {0}...";

					public static LocString DOWNLOADING_SAVE_FILE = "Downloading Save File\n\n{0} {1}%\n({2}/{3} chunks)";
					public static LocString TCP_DOWNLOADING_SAVE_FILE = "Downloading LAN Save File\n\n{0} {1}%\n({2} remaining)";
					public static LocString DOWNLOAD_COMPLETE = "Download Complete!\n\n{0} 100%\n({1}/{2} chunks)\n\nLoading world...";

					public static LocString CONNECTION_FAILED = "Failed to connect to host.";


                    public class NETWORKINDICATORS
					{
						public static LocString DEGRADED_JITTER = "Network jitter is elevated";
                        public static LocString DEGRADED_LATENCY = "Latency is elevated";
                        public static LocString DEGRADED_PACKETLOSS = "Packet loss detected";
                        public static LocString DEGRADED_SERVERPERFORMANCE = "Server performance is reduced";

                        public static LocString BAD_JITTER = "Network jitter is very high";
                        public static LocString BAD_LATENCY = "Latency is very high";
                        public static LocString BAD_PACKETLOSS = "Severe packet loss detected";
                        public static LocString BAD_SERVERPERFORMANCE = "Server performance is critically low";
                    }

				}
				public class SYNC
				{
					public static LocString HARDSYNC_INPROGRESS = "Hard sync in progress!";
					public static LocString FINALIZING_SYNC = "All players are ready!\nPlease wait...";
					public static LocString WAITING_FOR_PLAYERS_SYNC = "Waiting for players ({0}/{1} ready)...\n";

					// New world sync menu
					public static LocString CLIENT_SYNC_PROGRESS = "Client Sync Progress";
					public static LocString CLIENT_PROGRESS = "{0}: {1} {2}%";
					public static LocString CLIENT_CHUNK_SYNC_DATA = "({0}/{1})";
					public static LocString CLIENT_SYNC_COMPLETE = "[COMPLETE]";
					public static LocString ALL_CLIENTS_SYNCED = "ALL CLIENTS SYNCHRONIZED!\nWAITING FOR THEM TO LOAD!";

					public static LocString PROGRESS_BAR_FILLED = "|";
					public static LocString PROGRESS_BAR_EMPTY = " ";
					public static LocString PROGRESS_BAR = "[{0}]";

					public class READYSTATE
					{
						public static LocString READY = "Ready";
						public static LocString UNREADY = "Loading";
						public static LocString UNKNOWN = "Unknown";
					}

					public class DLCSYNC
					{
						public static LocString WRONGDLC_BASEGAME = "Server requires Spaced Out, cannot join without SpacedOut active!";
						public static LocString WRONGDLC_SPACEDOUT = "Server requires Base Game, cannot join with Spaced Out active!";
						public static LocString WRONGDLC_LISTHEADER = "Server requires the following DLCs which are not installed or active:";
					}
					public class MODSYNC
					{
						public static LocString TITLE = "Mod Differences Detected!";
						public static LocString TEXT = "The game you want to join has different mods active than you.\nDo you want to synchronize your mods?";
						public static LocString TODISABLE = "• {0} mods will be disabled";
						public static LocString TOENABLE = "• {0} mods will be enabled";
						public static LocString MISSING = "• {0} mods are missing and will be subscribed to.";

						public static LocString CONFIRM_SYNC = "Yes, synchronize my mods and restart";
						public static LocString DENY_SYNC = "No, connect anyway";
						public static LocString CANCEL = "No, go back to the main menu";
					}
				}
			}

			public static LocString WORK_IN_PROGRESS = "This feature is currently not finished and will be made usable in a future update.";
			///Unity Ui big composite screen, these get automatically applied, and are auto generated from the unity project
			/// <summary>
			public class FRIENDSONLYMODE
			{
				public static LocString LOBBY_VISIBILITY_PUBLIC = "Public";
				public static LocString LOBBY_VISIBILITY_FRIENDSONLY = "Friends Only";
			}

			public class MP_CHATBOX
			{
				public class LINK_IN_CHAT
				{
					public static LocString TEXT = "Link in Chat";
					public static LocString TOOLTIP = "Links this object in the multiplayer chat window.";
				}
				public class TEXTINPUT
				{
					public class INPUT
					{
						public class TEXTAREA
						{
							public static LocString PLACEHOLDER = "Enter Text...";
						}
					}
				}
				public class TOPBAR
				{
					public static LocString LABEL = "Chat";
					public static LocString TOOLTIP = "Toggle the ONI-Together chat window.";
					public class FILTERBUTTON
					{
						public static LocString TEXT = "Settings";
						public class DROPDOWNCONTENT
						{
							public class RESETPOS
							{
								public static LocString LABEL = "Reset Position";
							}
							public class RESETSIZE
							{
								public static LocString LABEL = "Reset Size";
							}
						}
					}
				}
			}




			public class MP_SCREEN
			{
				public class MAINMENU
				{
					public static LocString HOSTINGTITLE = "Hosting";
					public class HOSTGAMEBUTTON
					{
						public static LocString TEXT = "Host Game";
					}
					public static LocString JOININGTITLE = "Joining";
					public class JOINVIABUTTONS
					{
						public class STEAM
						{
							public static LocString TEXT = "Steam";
						}
						public class CODE
						{
							public static LocString TEXT = "Code";
						}
						public class LAN
						{
							public static LocString TEXT = "LAN";
						}
					}
					public class STEAMJOIN
					{
						public class JOINVIASTEAM
						{
							public static LocString TEXT = "Join via Steam";
						}
						public class OPENLOBBYLISTBUTTON
						{
							public static LocString TEXT = "Open Lobby Browser";
						}
					}
					public class LOBBYCODEJOIN
					{
						public class INPUT
						{
							public class TEXTAREA
							{
								public static LocString PLACEHOLDER = "Enter Lobby Code...";
								public static LocString TEXT = "​";
							}
						}
						public class JOINWITHCODEBUTTON
						{
							public static LocString TEXT = "Join with Code";
						}
					}
					public class LANJOIN
					{
						public class DISPLAYNAME
						{
							public static LocString TEXT = "Display Name";
							public static LocString PLACEHOLDER = "Player";
						}
						public class INPUTS
						{
							public class IPINPUT
							{
								public class TEXTAREA
								{
									public static LocString PLACEHOLDER = "Enter IP address...";
									public static LocString TEXT = "​";
								}
							}
							public class PORT
							{
								public class TEXTAREA
								{
									public static LocString PLACEHOLDER = "Enter Port...";
									public static LocString TEXT = "​";
								}
							}
						}
						public class JOINLANBUTTON
						{
							public static LocString TEXT = "Join LAN address";
						}
					}
					public class CANCEL
					{
						public static LocString TEXT = "Cancel";
					}
				}
				public class HOSTMENU
				{
					public static LocString TITLE = "Host Lobby Settings";
					public class HOSTVIABUTTONS
					{
						public class STEAM
						{
							public static LocString TEXT = "Steam";
						}
						public class LAN
						{
							public static LocString TEXT = "LAN";
						}
					}
					public class LOBBYSIZE
					{
						public static LocString LABEL = "Lobby Size:";
						public class LOBBYSIZEINPUT
						{
							public class TEXTAREA
							{
								public static LocString PLACEHOLDER = "Enter Lobby Size...";
								public static LocString TEXT = "4​";
							}
						}
					}
					public class STEAMHOSTING
					{
						public class FRIENDSONLY
						{
							public static LocString LABEL = "Private Lobby:";
							public static LocString STATE = "Friends Only";
						}
						public class PASSWORD
						{
							public static LocString PASSWORDTITLE = "Password (optional):";
						}
						public class PASSWORDINPUT
						{
							public class TEXTAREA
							{
								public static LocString PLACEHOLDER = "Leave empty for no password";
								public static LocString TEXT = "​";
							}
						}
					}
					public class LANHOSTING
					{
						public class IPTARGET
						{
							public static LocString LABEL = "Host IP:";
							public class INPUT
							{
								public class TEXTAREA
								{
									public static LocString PLACEHOLDER = "Enter IP address...";
									public static LocString TEXT = "127.0.0.1​";
								}
							}
						}
						public class PORT
						{
							public static LocString LABEL = "Port";
							public class INPUT
							{
								public class TEXTAREA
								{
									public static LocString PLACEHOLDER = "Enter Port...";
									public static LocString TEXT = "8080​";
								}
							}
						}
					}
					public class ADDITIONALSETTINGS
					{
						public static LocString TEXT = "Additional Lobby Settings";
					}
					public class BUTTONS
					{
						public class CANCEL
						{
							public static LocString TEXT = "Cancel";
						}
						public class STARTHOSTING
						{
							public static LocString TEXT = "Start Hosting";
						}
					}
				}
				public class LOBBYLIST
				{
					public static LocString TITLE = "Public Lobby Browser";
					public class SEARCHBAR
					{
						public class INPUT
						{
							public class TEXTAREA
							{
								public static LocString PLACEHOLDER = "Search Lobbies...";
								public static LocString TEXT = "​";
							}
						}
					}
					public class INFO
					{
						public static LocString WORLD = "World Name";
						public static LocString HOST = "Host";
						public static LocString PLAYERS = "Players";
						public static LocString CYCLE = "Cycle";
						public static LocString DUPES = "Dupes";
						public static LocString PING = "Ping";
					}
					public class SCROLLAREA
					{
						public class CONTENT
						{
							public class NOLOBBIES
							{
								public static LocString LABEL = "No public lobbies found. Try hosting your own!";
							}
							public class ENTRYPREFAB
							{
								public class JOINLOBBYBUTTON
								{
									public static LocString TEXT = "Join";
								}
							}
						}
					}
				}				
				public class TOPBAR
				{
					public static LocString LABEL = "Multiplayer";
				}
				public class ADDITIONALHOSTSETTINGS
				{
					public static LocString TITLE = "Additional Lobby Settings";
				}
			}

			///Unity UI password input screen, these get automatically applied
			public class MP_PASSWORD_DIALOGUE
			{
				public class HOSTMENU
				{
					public static LocString TITLE = "Password Required!";
					public static LocString PASSWORDTITLE = "Enter password of Lobby:";
					public static LocString PASSWORD_INCORRECT = "Incorrect password!";
					public class PASSWORDINPUT
					{
						public class TEXTAREA
						{
							public static LocString PLACEHOLDER = "Enter lobby password...";
							public static LocString TEXT = "";
						}
					}
					public class BUTTONS
					{
						public class CANCEL
						{
							public static LocString TEXT = "Cancel";
						}
						public class CONFIRM
						{
							public static LocString TEXT = "Confirm";
						}
					}
				}
				public class TOPBAR
				{
					public static LocString LABEL = "Joining password protected lobby";
				}
			}

			///Unity UI for multiplayer lobby state screen

			public class MP_LOBBY_STATE_DIALOGUE
			{
				public class TOPBAR
				{
					public static LocString LABEL = "Multiplayer Session";
				}
				public static LocString LOBBYCODETITLE = "Lobby Code:";
				public class INVITEFRIENDS
				{
					public static LocString TEXT = "Invite Friends";
				}
				public class ENDSESSION
				{
					public static LocString TEXT = "End Session";
				}
			}
			
			public class TOOLS
			{
				public class FILTERLAYERS
				{
					public class OBJECTS
					{
						public static LocString NAME = "Objects";
						public static LocString TOOLTIP = "Show/hide all objects with network activity";
					}

					public class GASSYNC
					{
						public static LocString NAME = "Gas Sync";
						public static LocString TOOLTIP = "Show/hide gas sync network activity";
					}

					public class LIQUIDSYNC
					{
						public static LocString NAME = "Liquid Sync";
						public static LocString TOOLTIP = "Show/hide liquid sync network activity";
					}

					public class ANIMSYNC
					{
						public static LocString NAME = "Anim Sync";
						public static LocString TOOLTIP = "Show/hide animation sync indicators";
					}

					public class VIEWPORTS
					{
						public static LocString NAME = "Viewports";
						public static LocString TOOLTIP = "Show/hide other players\u0027 camera viewports";
					}

					public class GROUPS
					{
						public static LocString NAME = "Interest Groups";
						public static LocString TOOLTIP = "Show/hide network interest group regions";
					}
				}
			}

			public class OVERLAYS
			{
				public class NETWORKACTIVITY
				{
					public static LocString NAME = "Network Activity";
					public static LocString DESCRIPTION = "Shows real-time network sync activity per object";
					public static LocString BUTTON = "Network";
					public static LocString TOOLTIP = "Displays network activity per object";
					public static LocString HOVER_TOOLTIP = "Usage: {0}\nNet ID: {1}\nSync Mode: {2}\nLast synced: {3}";
					public static LocString HOVER_HIGH = "High ({0}/s)";
					public static LocString HOVER_MEDIUM = "Medium ({0}/s)";
					public static LocString HOVER_LOW = "Low ({0}/s)";
					public static LocString HOVER_IDLE = "Idle (No activity)";
					public static LocString SYNC_MODE_OXYSYNC = "OxySync";
					public static LocString SYNC_MODE_ADHOC = "Ad-hoc";
					public static LocString LAST_SYNCED_NOW = "just now";
					public static LocString LAST_SYNCED_SECS = "{0}s ago";
					public static LocString LAST_SYNCED_MINS = "{0}m ago";
					public static LocString LAST_SYNCED_NEVER = "never";
				}
			}

			// In-game sync HUD, toggled with Shift+F3 (ONI_Together/DebugTools/SyncHud.cs).
			public class SYNC_HUD
			{
				public static LocString TITLE = "Sync HUD (Shift+F3)";
				public static LocString ROLE_HOST = "Host";
				public static LocString ROLE_CLIENT = "Client";
				public static LocString NOT_IN_SESSION = "Not in a multiplayer session.";
				public static LocString TICK = "Server tick: {0} TPS configured, {1:F1}/s measured";
				public static LocString TICK_CLIENT = "Server tick: {0} TPS configured (host's setting applies)";
				public static LocString SPEED = "Game speed: {0}";
				public static LocString PAUSED = "paused";
				public static LocString RTT = "RTT: {0}";
				public static LocString TRAFFIC_IN = "In: {0:F1} KB/s, {1:F0} packets/s";
				public static LocString TRAFFIC_OUT = "Out: {0:F1} KB/s, {1:F0} packets/s";
				public static LocString POSITIONS = "Position updates: {0:F0}/s, drawn {1:F0} ms behind";
				public static LocString POSITIONS_HOST = "Duplicant updates sent: {0:F0}/s full rate, {1:F0}/s off-world snapshots";
				public static LocString ENTITY_EVENTS = "Last minute: {0} snaps, {1} resyncs, {2} holds, {3} anim overrides";
				public static LocString CELL_SYNC = "Cell sync ({0}): view {1} ms, world {2} ms, other {3} ms";
				public static LocString CELL_TIERS = "Player {0}: chunks {1} / {2} / {3}, budget {4:F0} B/s";
				public static LocString COMMANDS = "Commands: {0} pending, {1} rejected, {2} lost";
				public static LocString COMMANDS_OFF = "Commands: pipeline off";
				public static LocString CLOCK = "Host clock: {0:+0;-0} ms vs. this PC";
				public static LocString CLOCK_UNKNOWN = "Host clock: no position sample yet";
			}

			// Shared universe: home picker (ONI_Together/SharedUniverse/HomePickerScreen.cs, HomeCrewScreen.cs) and claim messages.
			public class SHARED_UNIVERSE
			{
				public class PICKER
				{
					public static LocString TITLE = "Choose your home world";
					public static LocString INTRO = "Each player owns one home asteroid in this shared universe.\nEveryone can still visit and work on every asteroid.";
					public static LocString HEADER_WORLD = "Asteroid";
					public static LocString HEADER_BIOME = "Biome";
					public static LocString HEADER_STATUS = "Status";
					public static LocString BIOME_FORMAT = "{0}, {1}";
					public static LocString START_WORLD_SUFFIX = " (start)";
					public static LocString STATUS_FREE_CREW = "Free: a new crew is printed";
					public static LocString STATUS_FREE_COLONY = "Free: {0} duplicants already live here";
					public static LocString STATUS_YOURS = "Your home ({0} duplicants)";
					public static LocString STATUS_TAKEN = "Home of {0} ({1} duplicants)";
					public static LocString STATUS_NOPOD = "No Printing Pod";
					public static LocString STATUS_PENDING = "Claim sent...";
					public static LocString DETAIL_PRINT = "Claiming {0} prints a starting crew of {1} duplicants at its Printing Pod.\nChoose them with the game's cards, or let the host roll them.";
					public static LocString DETAIL_TAKE_OVER = "{0} already has {1} duplicants (the crew of the universe's first landing).\nClaiming it makes them yours; nobody new is printed.";
					public static LocString BUTTON_CHOOSE_CREW = "Choose crew...";
					public static LocString BUTTON_RANDOM_CREW = "Claim with a random crew";
					public static LocString BUTTON_MOVE_IN = "Make it my home";
					public static LocString BUTTON_LATER = "Later";
					public static LocString BUTTON_CLOSE = "Close";
					public static LocString TOOLTIP_CHOOSE_CREW = "Pick the starting duplicants on the game's own cards (reroll, interests, standard or bionic).";
					public static LocString TOOLTIP_RANDOM_CREW = "The host rolls three starting duplicants for you.";
					public static LocString TOOLTIP_LATER = "Close the picker. It stays in the pause menu (Home World).";
					public static LocString BLOCK_WAITING = "Waiting for the host to describe the universe...";
					public static LocString BLOCK_NOT_SHARED = "This game is not a shared universe.";
					public static LocString BLOCK_HAS_HOME = "Your home is {0}.";
					public static LocString BLOCK_PENDING = "Claim for {0} sent. Waiting for the host (it waits while a player is joining)...";
					public static LocString BLOCK_NOTHING_OFFERED = "No home world is free right now.";
					public static LocString BLOCK_NOTHING_SELECTED = "Select a free home world.";
					public static LocString BLOCK_NO_KEY = "This game has no lasting player id, so it cannot own a home.";
					public static LocString LAST_REFUSED = "The host refused the last claim: {0}";
					public static LocString LAST_NO_ANSWER = "The host did not answer the last claim ({0}). Try again.";
					public static LocString NOT_SENT = "Not sent: {0}";
				}

				public class CREW
				{
					public static LocString TITLE = "Starting crew for {0}";
					public static LocString HINT = "Reroll and adjust them as at the start of a new colony. They arrive at the Printing Pod of {0}.";
					public static LocString BUTTON_CONFIRM = "Claim with this crew";
					public static LocString BUTTON_BACK = "Back";
					public static LocString UNAVAILABLE = "The duplicant cards could not be opened ({0}). Use \"Claim with a random crew\" instead.";
				}

				public class BIOMES
				{
					public static LocString UNKNOWN = "Unknown";
					public static LocString TERRA = "Terra";
					public static LocString FOREST = "Forest";
					public static LocString SWAMP = "Swamp";
					public static LocString PREHISTORIC = "Prehistoric";
					public static LocString AQUATIC = "Aquatic";
					public static LocString FROZEN = "Frozen (Ceres)";
					public static LocString METALLIC_SWAMP = "Metallic Swampy";
					public static LocString BADLANDS = "Badlands";
					public static LocString FLIPPED = "Flipped";
					public static LocString RADIOACTIVE_OCEAN = "Radioactive Ocean";
					public static LocString SHATTERED = "Shattered Ceres";
					public static LocString ARBORIA = "Arboria";
					public static LocString ARIDIO = "Aridio";
					public static LocString OASIS = "Oasisse";
					public static LocString OCEANIA = "Oceania";
					public static LocString VOLCANIC = "Volcanea";
				}

				public class DIFFICULTY
				{
					public static LocString UNKNOWN = "difficulty unknown";
					public static LocString EASY = "easy";
					public static LocString MEDIUM = "medium";
					public static LocString HARD = "hard";
				}

				// One per Shared.SharedUniverse.ClaimOutcome (field name = enum name in upper case).
				public class OUTCOMES
				{
					public static LocString CLAIMED = "claimed, starting crew printed";
					public static LocString CLAIMEDEXISTINGCOLONY = "claimed, the duplicants living there are yours";
					public static LocString ALREADYYOURS = "already your home";
					public static LocString INVALIDPLAYER = "this player cannot own a home (no lasting player id)";
					public static LocString NOTCLAIMABLE = "not one of the universe's home worlds";
					public static LocString TAKENBYOTHER = "another player owns this world";
					public static LocString ALREADYHASHOME = "you already have a home";
					public static LocString NOTSHAREDUNIVERSE = "this save is not a shared universe";
					public static LocString UNKNOWNPLAYER = "the host does not know this connection yet";
					public static LocString NOPRINTINGPOD = "the world has no Printing Pod";
					public static LocString INVALIDCREW = "the chosen crew was not valid";
					public static LocString SPAWNFAILED = "printing the crew failed";
					public static LocString EXPIRED = "the request expired while players were joining";
				}

				public class MENU
				{
					public static LocString HOME_WORLD = "Home World";
				}

				public class CHAT
				{
					public static LocString HOMES_FREE = "Shared universe: {0} home worlds are free and you have none yet. Pick one in the pause menu (Home World).";
					public static LocString CLAIMED = "{0} claimed {1} as their home ({2} duplicants printed).";
					public static LocString MOVED_IN = "{0} made {1} their home.";
					public static LocString REFUSED = "Claim refused: {0}";
				}

				// "Host shared universe" dialog (ONI_Together/SharedUniverse/HostUniverseScreen.cs), opened from the Multiplayer menu.
				public class HOST
				{
					public static LocString MENU_BUTTON = "Host shared universe";
					public static LocString TITLE = "Host a shared universe";
					public static LocString INTRO = "Creates a new universe in which every player claims a home asteroid.\nEveryone can still visit and work on every asteroid.";
					public static LocString COLONY = "Colony name";
					public static LocString COLONY_HINT = "random";
					public static LocString SEED = "Seed";
					public static LocString SEED_HINT = "random";
					public static LocString HOMES = "Home asteroids";
					public static LocString HOMES_VALUE = "{0} homes: {1}";
					public static LocString HOMES_UNAVAILABLE = "{0} homes need DLC that is not active: {1}";
					public static LocString SCALE = "Universe scale";
					public static LocString SCALE_STANDARD = "Standard (16 worlds · 6 homes)";
					public static LocString SCALE_MEDIUM24 = "Medium Classic (24 worlds · 8 homes)";
					public static LocString SCALE_LARGE = "Large (32 worlds · 12 homes)";
					public static LocString STYLE = "Home start style";
					public static LocString STYLE_MOONLET = "Spaced Out Moonlets";
					public static LocString STYLE_CLASSIC = "Classic Asteroids (240x380)";
					public static LocString STYLE_MIXED = "Mixed (Classic + Moonlets)";
					public static LocString RESEARCH = "Research";
					public static LocString RESEARCH_PER_PLAYER = "Per-player target (shared tech tree)";
					public static LocString RESEARCH_GLOBAL = "One global queue (vanilla)";
					public static LocString SCHEDULES = "Schedules";
					public static LocString SCHEDULES_PER_PLAYER = "Per-player schedules (switchable)";
					public static LocString SCHEDULES_SHARED = "Shared list (vanilla)";
					public static LocString MAIL = "Printing Pod mail";
					public static LocString MAIL_ON_HALF = "On (0.5 cycle transit)";
					public static LocString MAIL_ON_INSTANT = "On (instant delivery)";
					public static LocString MAIL_ON_ONE = "On (1 cycle transit)";
					public static LocString MAIL_ON_CUSTOM = "On ({0} cycle transit)";
					public static LocString MAIL_OFF = "Off";
					public static LocString ADDR_KIND_TAILSCALE = "Tailscale";
					public static LocString ADDR_KIND_LAN = "LAN";
					public static LocString ADDR_KIND_LOCAL = "Local";
					public static LocString DETECTED_ADDR = "Detected host address: {0} ({1})";
					public static LocString LARGE_CLASSIC_RAM_HINT = "Note: Large Classic peaks around 15 GB RAM during worldgen (32 GB host recommended). Large Mixed uses ~13.5 GB.";
					public static LocString COPY_ADDRESS_BUTTON = "Copy Server Address ({0})";
					public static LocString COPY_ADDRESS_CHAT = "Copied server address to clipboard: {0}";
					public static LocString STORIES = "Story traits";
					public static LocString STORIES_NONE = "None (a seed always gives the same universe)";
					public static LocString STORIES_RANDOM = "Five at random, like a new game";
					public static LocString STORIES_ALL = "All";
					public static LocString STORIES_LIST = "Custom: {0}";
					public static LocString PRINTING = "Printing Pods";
					public static LocString PRINTING_PER_WORLD = "Each home prints on its own timer";
					public static LocString PRINTING_SHARED = "One timer for every pod (vanilla)";
					public static LocString ROLE = "This computer";
					public static LocString ROLE_PLAY = "I play too (I get the start world)";
					public static LocString ROLE_DEDICATED = "Dedicated server (I only host)";
					public static LocString TRANSPORT = "Connection";
					public static LocString TRANSPORT_STEAM = "Steam (friends join through Steam)";
					public static LocString TRANSPORT_LAN = "LAN / IP address";
					public static LocString STEAM_UNAVAILABLE = "Steam is not running, so only LAN hosting is possible.";
					public static LocString FRIENDS_ONLY = "Steam friends only";
					public static LocString IP = "Address players connect to";
					public static LocString PORT = "Port";
					public static LocString LOBBY = "Max players";
					public static LocString LOBBY_HINT = "{0}";
					public static LocString CHANGE = "Change";
					public static LocString ON = "On";
					public static LocString OFF = "Off";
					public static LocString ENV_NOTE = "Set for this session by {0}.";
					public static LocString NEXT_STEPS_PLAY = "After the worlds are generated, pick your starting crew and press Embark. Hosting starts after the first save.";
					public static LocString NEXT_STEPS_DEDICATED = "The first landing's crew is picked automatically; hosting starts after the first save. The first player to claim the start world takes over that crew.";
					public static LocString BUTTON_CREATE = "Create and host";
					public static LocString BUTTON_CANCEL = "Cancel";
					public static LocString BUSY = "A new universe is already being created.";
					public static LocString NOT_ON_MAIN_MENU = "Start a shared universe from the main menu.";
					public static LocString FAILED_TITLE = "Shared universe";
					public static LocString FAILED = "Creating the shared universe stopped: {0}\n\nThe game log has the details (search for \"auto new\").";
					public static LocString HOSTING_CHAT = "The shared universe is hosted ({0}). Players join through the Multiplayer menu and claim a home in the pause menu (Home World).";
					public static LocString HOSTING_STEAM = "Steam lobby";

					// One per Shared.SharedUniverse.HostProblem.
					public class PROBLEMS
					{
						public static LocString COLONYNAME = "The colony name may use up to 40 letters, digits, spaces, '-' and '_'.";
						public static LocString SEED = "The seed must be a whole number from 0 to 2147483647, or blank for a random one.";
						public static LocString HOMES = "That number of homes is not available.";
						public static LocString STORYTRAITS = "The story traits must be none, random, all or story ids separated by commas.";
						public static LocString IP = "Enter the address players connect to.";
						public static LocString PORT = "The port must be between 1 and 65535.";
						public static LocString LOBBYSIZE = "Max players must be between {0} and {1}, or blank.";
					}
				}

				// Names of the cluster variants in the game's own new-game screens (registered at Db.Initialize).
				public class CLUSTER
				{
					public static LocString NAME = "ONI Together Shared Universe";
					public static LocString NAME_HOMES = "ONI Together Shared Universe ({0} homes)";
					public static LocString NAME_CLASSIC = "ONI Together Shared Universe (Classic)";
					public static LocString NAME_MIXED = "ONI Together Shared Universe (Classic + Moonlet Mixed)";
					public static LocString NAME_LARGE = "ONI Together Shared Universe (Large, 32 worlds)";
					public static LocString NAME_LARGE_CLASSIC = "ONI Together Shared Universe (Large Classic, 32 worlds)";
					public static LocString NAME_LARGE_MIXED = "ONI Together Shared Universe (Large Mixed, 32 worlds)";
					public static LocString NAME_24_CLASSIC = "ONI Together Shared Universe (24-World Classic, 8 homes)";
					public static LocString STYLE_TAG_CLASSIC = "Classic";
					public static LocString STYLE_TAG_MOONLET = "Moonlet";
					public static LocString DESCRIPTION = "Multiplayer universe for ONI Together: {0} starting moonlets for players to claim ({1}) and shared outer worlds. Requires {2}.\nBest started from the Multiplayer menu (Host shared universe).";
					public static LocString DLC_EXPANSION1 = "Spaced Out!";
					public static LocString DLC_DLC2 = "the Frosty Planet Pack";
					public static LocString DLC_DLC4 = "the Prehistoric Planet Pack";
					public static LocString DLC_DLC5 = "the Aquatic Planet Pack";
					public static LocString LIST_AND = " and ";
				}
			}

			public class PER_PLAYER
			{
				public static LocString UNOWNED = "Nobody";
				public static LocString RESEARCH_YOURS = "Your research: {0}";
				public static LocString RESEARCH_TARGET_FORMAT = "{0} (now: {1} {2}%)";
				public static LocString RESEARCH_NONE = "nothing selected";
				public static LocString RESEARCH_OTHERS = "Other players: {0}";
				public static LocString RESEARCH_OTHERS_NONE = "Other players: nothing selected";
				public static LocString RESEARCH_ROUTING = "Research stations on your home work on your queue; stations on unclaimed worlds help {0}.";
				public static LocString SCHEDULE_VIEW = "Schedules of {0}";
				public static LocString SCHEDULE_VIEW_ALL = "Schedules of everybody";
				public static LocString SCHEDULE_VIEW_TOOLTIP = "Click to show the next player's schedules. Anyone may edit any schedule.";
				public static LocString SCHEDULE_NAME_FORMAT = "{0}'s Schedule";
				public static LocString SCHEDULE_COPY_FORMAT = "{1} ({0})";
				public static LocString TABLE_VIEW = "Viewing: {0} (click to switch)";
				public static LocString TABLE_VIEW_ALL = "Viewing: Everybody (click to switch)";
				public static LocString TABLE_VIEW_TOOLTIP = "Click to switch between your colony, other players, and everybody. Default settings apply only to the viewed player.";
			}

			public class POD_MAIL
			{
				public static LocString TITLE = "Printing Pod Mail";
				public static LocString STATUS = "Outbox: {0} of {1}";
				public static LocString READY = "Ready to send.";
				public static LocString HOME_FORMAT = "{0} ({1})";
				public static LocString DESTINATION = "Send to: {0}";
				public static LocString DESTINATION_NONE = "Send to: choose a home";
				public static LocString DESTINATION_TOOLTIP = "Click to pick the next home. Only other players' claimed homes can receive mail.";
				public static LocString AUTO_ON = "Auto-send when full: on";
				public static LocString AUTO_OFF = "Auto-send when full: off";
				public static LocString AUTO_TOOLTIP = "When on, the outbox leaves by itself as soon as it reaches its capacity.";
				public static LocString SEND_NOW = "Send now";
				public static LocString SEND_NOW_TOOLTIP = "Send everything in the outbox now. Items keep their mass, temperature, germs and freshness.";
				public static LocString SHIPMENT_TO = "To {0}: {1}, arrives in {2}";
				public static LocString SHIPMENT_FROM = "From {0}: {1}, arrives in {2}";
				public static LocString NO_SHIPMENTS = "No mail in transit.";
				public static LocString REFUSED_DISABLED = "Pod mail is off on this server.";
				public static LocString REFUSED_NOT_CLAIMED = "Only a claimed home's pod can send mail.";
				public static LocString REFUSED_NO_DESTINATION = "Choose a destination first.";
				public static LocString REFUSED_BAD_DESTINATION = "The destination is no longer another player's home.";
				public static LocString REFUSED_EMPTY = "The outbox is empty.";
				public static LocString ARRIVED_POPUP = "Mail from {0}: {1}";
				public static LocString EXPAND = "Configure";
				public static LocString COLLAPSE = "Hide";
				public static LocString EXPAND_TOOLTIP = "Show or hide the cross-asteroid mail item filter, capacity slider, and send controls.";
				public static LocString SHIPMENTS_SUMMARY = "In transit: {0} (next in {1})";
				public static LocString SHIPMENTS_MORE = "...and {0} more in transit";
				public static LocString OPEN_CARD = "Open mail card";
				public static LocString CLOSE_CARD = "Close mail card";
				public static LocString OPEN_CARD_TOOLTIP = "Open the mail card beside this panel: where to send, sending, the mail in transit, the outbox capacity and the items to send (with search).";
				public static LocString CARD_TITLE = "Pod Mail: {0}";
				public static LocString SECTION_DESTINATION = "Send to";
				public static LocString SECTION_SEND = "Sending";
				public static LocString SECTION_TRANSIT = "In transit";
				public static LocString SECTION_CAPACITY = "Outbox capacity";
				public static LocString SECTION_FILTER = "Items to send";
				public static LocString NO_DESTINATIONS = "No home can receive mail yet: another player has to claim one first.";
				public static LocString DESTINATION_CURRENT = "{0} (chosen)";
				public static LocString DESTINATION_PICK_TOOLTIP = "Send this pod's mail to this home. Only other players' claimed homes can receive mail.";
			}

			public class SERVER_MODE
			{
				public static LocString PLAYER_DISCONNECTED_PAUSED = "{0} disconnected; the game has been automatically paused.";
				public static LocString QUICK_SL_PAUSE_SAVE = "Quick Save Checkpoint (Ctrl+F5)";
				public static LocString QUICK_SL_PAUSE_LOAD = "Quick Load / Checkpoints (Ctrl+F9)";
				public static LocString QUICK_SL_DIALOG_TITLE = "Quick SL — Checkpoints";
				public static LocString QUICK_SL_DIALOG_INTRO = "Host-only checkpoints (skipping timelapse screenshots). Rolling back automatically saves a Pre-SL backup and reloads all connected players to the chosen checkpoint (paused).";
				public static LocString QUICK_SL_INTERVAL_BUTTON = "Auto Save: {0}";
				public static LocString QUICK_SL_SAVE_NOW_BUTTON = "Save Checkpoint Now (Ctrl+F5)";
				public static LocString QUICK_SL_LOAD_LATEST_BUTTON = "Rollback To Latest: {0}";
				public static LocString QUICK_SL_ROW_LOAD_BUTTON = "Rollback";
				public static LocString QUICK_SL_CLOSE_BUTTON = "Close";
				public static LocString QUICK_SL_CONFIRM_TEXT = "Rollback everyone to {0}?\nCurrent progress will be backed up as [Pre-SL] first; all players will automatically reload and start paused.";
				public static LocString QUICK_SL_CONFIRM_YES = "Confirm Rollback";
				public static LocString QUICK_SL_CONFIRM_NO = "Cancel";
				public static LocString QUICK_SL_EMPTY = "No checkpoints saved yet. Click 'Save Checkpoint Now' or wait for the next auto-checkpoint.";
				public static LocString QUICK_SL_SAVED_MANUAL = "Saved manual checkpoint: Cycle {0} ({1}%) — press Ctrl+F9 to rollback.";
				public static LocString QUICK_SL_SAVED_AUTO = "Auto-saved Quick SL checkpoint: Cycle {0} ({1}%).";
				public static LocString QUICK_SL_SAVE_FAILED = "Could not save checkpoint (see Player.log).";
				public static LocString QUICK_SL_RELOAD_FAILED = "Rollback failed: {0}";
				public static LocString QUICK_SL_HOST_RELOADING = "Rolling back to checkpoint {0}...";
				public static LocString QUICK_SL_CLIENT_WAITING = "Host is rolling back to checkpoint {0}. Waiting to auto-reconnect...";
				public static LocString QUICK_SL_CLIENT_DOWNLOADING = "Host finished rollback. Downloading checkpoint save...";
				public static LocString QUICK_SL_CLIENT_TIMEOUT = "Timed out waiting for the host to finish rolling back. You can rejoin manually from the Multiplayer menu.";
				public static LocString QUICK_SL_CLIENT_SAVE_NOW_BUTTON = "Save Checkpoint Now";
				public static LocString QUICK_SL_CLIENT_SAVE_REQUESTED = "Asked the host to save a checkpoint. The list refreshes once it is saved; the host's reply is shown in chat.";
				public static LocString QUICK_SL_CLIENT_SAVE_UNAVAILABLE = "Chat is not ready yet, so the checkpoint request could not be sent.";
				public static LocString QUICK_SL_KIND_AUTO = "Auto";
				public static LocString QUICK_SL_KIND_MANUAL = "Manual";
				public static LocString QUICK_SL_KIND_PRERELOAD = "Pre-SL";
				public static LocString QUICK_SL_INT_OFF = "Off";
				public static LocString QUICK_SL_INT_QUARTER = "Every 0.25 Cycle";
				public static LocString QUICK_SL_INT_HALF = "Every 0.5 Cycle (Half Day)";
				public static LocString QUICK_SL_INT_FULL = "Every 1 Cycle";
				public static LocString QUICK_SL_INT_3M = "Every 3 Min (Unpaused)";
				public static LocString QUICK_SL_INT_5M = "Every 5 Min (Unpaused)";
			}
		}
	}
}
