# TCAMP modding API 2

Build a BepInEx plugin for Tiny Combat Arena multiplayer. This guide starts with a lobby setting that every player can see, then shows how to share data, react to aircraft changes, and add rules that use the official scoreboard.

**Target build** — TCAMP `v1.1.0-T` (API `2`, network revision `14`) for Tiny Combat Arena `0.18.2.1T` on Steam's `testers` branch. Build against the same `TCAMP.dll` that your players use.

**Start here**

- [Choose the right API](#choose-the-right-api)
- [Build your first plugin](#build-your-first-plugin)
- [Try the Flight Goals example](#try-the-flight-goals-example)

**Design a multiplayer feature**

- [Understand who owns a change](#understand-who-owns-a-change)
- [Choose how long data should live](#choose-how-long-data-should-live)
- [Register plugins and check requirements](#register-plugins-and-check-requirements)
- [Share values and player preferences](#share-values-and-player-preferences)
- [Send a custom message](#send-a-custom-message)
- [Add lobby controls and HUD messages](#add-lobby-controls-and-hud-messages)
- [Create a game mode and an objective](#create-a-game-mode-and-an-objective)

**Look up a behavior**

- [Read the session and roster](#read-the-session-and-roster)
- [Handle lifecycle events](#handle-lifecycle-events)
- [Read aircraft and request changes](#read-aircraft-and-request-changes)
- [Work with Unity objects and positions](#work-with-unity-objects-and-positions)
- [Monitor Mod Sync and diagnostics](#monitor-mod-sync-and-diagnostics)
- [Troubleshoot a plugin](#troubleshoot-a-plugin)
- [Test before sharing](#test-before-sharing)
- [Limits and source reference](#limits-and-source-reference)

## Choose the right API

Start with one question. **If a player joins a minute later, what should they see?**

For example, a late joiner needs the current rally point. They have no reason to see every click the host made while choosing it. Use a lobby choice for the current selection. Use a message for a one-time request such as “show me a reminder.”

| I want to… | Start with | What TCAMP handles |
| --- | --- | --- |
| Give the host a list of choices | `RegisterLobbyChoice` | Lobby row, selection, client display and late joins |
| Keep a shared counter for this mission | `RegisterSyncedValue<int>` | Host updates, snapshots and reset at match end |
| Let each player choose a display preference | `RegisterSyncedValue<T>` with `Authority.Owner` | One confirmed value per player |
| Send a one-time request or reply | `RegisterChannel` | Sender identity, message scope and rate limits |
| Add a local button to the aircraft card | `RegisterLobbyAircraftAction` | Row placement and click handling |
| Add selectable rules and shared progress | `RegisterGameMode` and `RegisterObjective` | Rule selection, progress and completion |
| Award official points | `HostAwardPoints` | Scoreboard totals and optional feed notification |
| Find out who is flying | `GetPlayers` or `TryGetPlayer` | A read-only copy of current roster information |
| Read aircraft state for a custom display | `TryGetAircraftSnapshot` | A copy of the latest replicated aircraft data |
| Attach a visual effect to a Unity object | `OnAfterPlayerAircraftSpawn` | A callback when a spawn attempt finishes |
| Find out why a plugin is quiet | `GetModIssues` and `GetDiagnostics` | Missing dependencies, message counters and snapshot status |

## Build your first plugin

This walkthrough creates **Rally Point**. The host picks **Tower** or **Hangar** in Mission Settings. Everyone sees the same selection in the lobby. When a player enters flight, their plugin displays the meeting point on their own HUD.

You can build this project outside the TCAMP repository. If you already have a working checkout and want to run a supplied example, skip to [Flight Goals](#try-the-flight-goals-example).

### 1. Prepare the project

Use Windows, BepInEx 5, a .NET SDK that can build `net472`, and the .NET Framework 4.7.2 targeting pack. Create a folder with this layout.

```text
RallyPoint/
  RallyPoint.csproj
  RallyPointPlugin.cs
  lib/
    TCAMP.dll
    BepInEx.dll
    UnityEngine.dll
    UnityEngine.CoreModule.dll
```

Copy the reference assemblies from your own installation.

| File | Where to find it |
| --- | --- |
| `TCAMP.dll` | The matching multiplayer build in `BepInEx/plugins` or the checkout's `src/bin/Release/net472` |
| `BepInEx.dll` | `BepInEx/core` |
| `UnityEngine.dll` and `UnityEngine.CoreModule.dll` | The game's `Arena_Data/Managed` directory |

Use the following contents for `RallyPoint.csproj`. The `Private="false"` entries keep the game and loader assemblies out of the plugin output.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net472</TargetFramework>
    <LangVersion>latest</LangVersion>
    <AssemblyName>RallyPoint</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="TCAMP" HintPath="lib/TCAMP.dll" Private="false" />
    <Reference Include="BepInEx" HintPath="lib/BepInEx.dll" Private="false" />
    <Reference Include="UnityEngine" HintPath="lib/UnityEngine.dll" Private="false" />
    <Reference Include="UnityEngine.CoreModule" HintPath="lib/UnityEngine.CoreModule.dll" Private="false" />
  </ItemGroup>
</Project>
```

### 2. Write the plugin

Save this complete class as `RallyPointPlugin.cs`. The two IDs serve different purposes. `example.rallypoint` identifies the plugin, and `example.rallypoint.place` identifies its setting. Use your own stable prefix when you publish a plugin.

```csharp
using System;
using BepInEx;
using TCAMultiplayer.Api;

[BepInPlugin(PluginId, "Rally Point", "1.0.0")]
[BepInDependency("com.tcamp.mod")]
public sealed class RallyPointPlugin : BaseUnityPlugin
{
    private const string PluginId = "example.rallypoint";
    private IDisposable _registration;
    private TcampLobbyChoice _place;

    private void Awake()
    {
        _registration = TcampApi.RegisterMod(PluginId, new Version(1, 0, 0));

        _place = TcampApi.RegisterLobbyChoice(
            PluginId + ".place",
            "RALLY POINT",
            new[] { "Tower", "Hangar" },
            defaultIndex: 0,
            order: 10);

        _place.OnChanged += PlaceChanged;
        TcampApi.OnPhaseChanged += PhaseChanged;
        Logger.LogInfo("Rally Point loaded");
    }

    private void PhaseChanged(TcampPhase previous, TcampPhase current)
    {
        if (current == TcampPhase.InGame)
            ShowRallyPoint();
    }

    private void PlaceChanged(int index)
    {
        Logger.LogInfo($"Rally point changed to {_place.Selected}");
        if (TcampApi.Phase == TcampPhase.InGame)
            ShowRallyPoint();
    }

    private void ShowRallyPoint()
    {
        TcampApi.ShowHudMessage($"Meet at the {_place.Selected}", 5f);
    }

    private void OnDestroy()
    {
        TcampApi.OnPhaseChanged -= PhaseChanged;
        if (_place != null)
        {
            _place.OnChanged -= PlaceChanged;
            _place.Dispose();
        }
        _registration?.Dispose();
    }
}
```

### 3. Build and install

Run this from the folder containing `RallyPoint.csproj`.

```powershell
dotnet build .\RallyPoint.csproj -c Release
```

1. Find `bin/Release/net472/RallyPoint.dll`.
2. With the game closed, place that DLL in `BepInEx/plugins/RallyPoint/` on each participating installation. Keep the original TCAMP and Unity assemblies in their normal locations.
3. Check the BepInEx log for `Rally Point loaded`. If the line is missing, fix the loader error before debugging multiplayer.
4. Have one player host a lobby. The host should see **RALLY POINT** in **Mission Settings**, initially set to **Tower**.
5. Join from a second installation. Change the host's selection to **Hangar**. The client should see the new value in a read-only row.
6. Enter flight. Each player should see **Meet at the Hangar**. A player joining the lobby after the selection should see **Hangar** without another click.

**Mod Sync transfers game content.** Each player installs their BepInEx plugins separately. This example calls `RegisterMod`, so leaving the plugin off one peer intentionally makes the lobby versions incompatible.

### 4. Understand the moving parts

| Line or method | Why it exists |
| --- | --- |
| `BepInDependency("com.tcamp.mod")` | BepInEx loads TCAMP before this plugin. |
| `Awake` | Registers the features once for the plugin's lifetime. The player may still be in the main menu. |
| `RegisterMod` | Includes this plugin's ID and exact version in TCAMP's multiplayer compatibility check. |
| `RegisterLobbyChoice` | Creates a host-controlled session setting. TCAMP keeps its value synchronized. |
| `PhaseChanged` | Reads the current selection when entering flight, even if it was set before this player joined. |
| `PlaceChanged` | Refreshes the display if a newer selection arrives while the player is already in flight. |
| `OnDestroy` | Removes static event handlers and releases both registration handles. |

The plugin never sends the HUD text over the network. Only the choice index needs to travel. Every installation uses that index to look up the label and draw its own message. This is why the choice order must be identical across peers.

## Try the Flight Goals example

[Flight Goals](../examples/FlightGoals/FlightGoals.cs) is a complete example with a [project file](../examples/FlightGoals/FlightGoals.csproj) that references the TCAMP project directly. It demonstrates a shared objective and a host-controlled bonus.

From the repository root, follow [Local Reference Assemblies](../README.md#local-reference-assemblies) once to populate `libs/`. Then build the example.

```powershell
dotnet build .\examples\FlightGoals\FlightGoals.csproj -c Release
```

The output is `examples/FlightGoals/bin/Release/net472/TCAMP.Example.FlightGoals.dll`. Install the same example version on each peer you use for the test.

1. Host a campaign lobby and select **Campaign challenge** under **CUSTOM RULES**.
2. Choose **50** or **100** under **Challenge bonus**.
3. The host counts campaign destruction events credited to a connected player. Everyone contributes to the same goal of three.
4. The player credited with the third event receives the selected bonus. The progress display can update on every peer, but only the host awards points.
5. Begin another match in the same lobby. The selected rule and bonus persist. Progress starts at zero.

The example listens to campaign events. A regular dogfight without campaign events will not advance it. Selecting **OFF** disables progress for this rule set.

## Understand who owns a change

A **peer** is one participant in the current session. The host is also a player. Every other peer is a client. Each installation runs its own copy of your plugin.

Consider a challenge where the team earns a bonus on its third checkpoint.

1. The host observes and validates a checkpoint crossing.
2. The host advances the shared objective.
3. Every peer reads the new progress and updates its own display.
4. When the goal is reached, the host awards the bonus through TCAMP's scoreboard.
5. A late joiner receives the current progress and points. Their plugin just draws the latest numbers.

This separates **deciding**, **remembering** and **showing**. The host decides official outcomes. TCAMP remembers the shared state. Each peer controls its presentation. If you grant points in a display callback, a late join or a recovered snapshot could grant them again.

### What a successful call means

| Call | What success tells you | What to check next |
| --- | --- | --- |
| `TryGetPlayer` | A roster entry exists | Check `IsConnected` and `IsAlive` if the action requires them. |
| `TryGetAircraftSnapshot` | A current living aircraft record was available | Check `HasDamageSnapshot` and `HasStoreReserves` for optional data. |
| Owner `TrySet` on a client | The update was submitted | Read the confirmed `Value` or observe `OnChanged`. |
| `SendToHost`, `SendToPeer` or `Broadcast` | The local API accepted the send | Use a reply or replicated state if the result matters. |
| `RequestAirfieldRepair` | The request was submitted | Read the callback for approval or refusal. |
| `HostAwardPoints` | The host accepted the scoreboard change | Read the scoreboard for the resulting total. |
| An aircraft method returning `TcampRequestResult.Success` | The host accepted the operation for the supplied aircraft | Read back the resulting state if you need the final counts or a rebuilt object. |

Use the API on the Unity game thread. Keep callbacks short. A callback can run during the call that caused the change. Set up any pending state before submitting a request. If you start background work, copy the small amount of data you need and return to the game thread before touching TCAMP or Unity objects.

## Choose how long data should live

**Authority** answers “who may write this?” **Scope** answers “when does this stop applying?” Choose both before picking a key or message format.

| `SyncScope` | Valid while… | Good use | What invalidates it |
| --- | --- | --- | --- |
| `Session` | The same multiplayer group is connected | A host's lobby setting | Leaving the session |
| `Match` | The same mission or round is active | A checkpoint count | Returning to the lobby or starting a new match |
| `AircraftLife` | The same player's current aircraft life is active | A per-flight acknowledgement | Losing that aircraft life or ending the match |
| `Loadout` | The same live aircraft has the same loadout revision | A check for the current configuration | A rearm, belt change, new life or match end |

The host assigns a **life ID** each time a player gets a new aircraft life. A repair may replace a Unity object without starting a new life. The **loadout epoch** is a revision number within a life. A configuration change can advance it while the player keeps flying the same aircraft.

### Follow a delayed action

Imagine a client sends a `Loadout` message. While it is in transit, the host approves a rearm.

| Moment | Session | Match | Peer | Life | Loadout epoch |
| --- | ---: | ---: | ---: | ---: | ---: |
| Message sent | 42 | 7 | 2 | 3 | 1 |
| After rearm | 42 | 7 | 2 | 3 | 2 |
| After respawn | 42 | 7 | 2 | 4 | 1 |

The original message expires at the rearm. An `AircraftLife` message would still be valid after that rearm, and would expire at the respawn. Even though the new aircraft starts at epoch 1 again, its life ID has changed.

A few timing details matter in practice.

- Match scope can begin while the mission is loading. Aircraft scopes additionally require a connected, living player with a current life, outside loading and away from the respawn wait.
- A loadout-scoped operation also needs a nonzero epoch. During initial spawn it can take time for all the information to arrive.
- The lobby may still display the previous match ID. Check `Phase` to tell whether a mission is active.
- Scoped values read as their defaults when the applicable scope is unavailable. A reserved player who reconnects to the same surviving life may see the value again.
- A message uses the scope at **send time**. If you schedule work for later, capture the original aircraft ID yourself and check it before sending. TCAMP cannot infer which aircraft you had in mind when your timer started.

## Register plugins and check requirements

Use the smallest registration that describes your plugin.

| Registration | When to use it |
| --- | --- |
| `[BepInDependency("com.tcamp.mod")]` | Your plugin needs TCAMP loaded to run. |
| `TcampApi.RegisterMod(id, version, requirements)` | Every peer needs this gameplay plugin at the same version. |
| `new ModDependency(id, minimumVersion)` | Your registered plugin needs another TCAMP-registered plugin or library on this installation. |
| `TcampApi.RegisterCompatibilityTag(id, fingerprint)` | A gameplay configuration also has to match between installations. |

A local overlay can use BepInEx's loader dependency and skip `RegisterMod` if other players do not need the overlay. Register a gameplay plugin before joining or hosting. Attempting to register it during an active session throws `InvalidOperationException`.

### Example with a required library

The remaining C# snippets are **members of a plugin class** unless marked otherwise. Use the same imports as Rally Point. Call the named setup method once from `Awake` and the matching cleanup method from `OnDestroy`. Each example is independent.

```csharp
private IDisposable _league;
private IDisposable _configuration;

private void RegisterLeague()
{
    _league = TcampApi.RegisterMod(
        "example.league",
        new Version(2, 0, 0),
        new ModDependency("example.rules", new Version(1, 2, 0)));

    _configuration = TcampApi.RegisterCompatibilityTag(
        "example.league.rules", "timed-rounds-v3");
}

private void ReportRequirements()
{
    foreach (string issue in TcampApi.GetModIssues())
        Logger.LogWarning(issue);
}

private void UnregisterLeague()
{
    _configuration?.Dispose();
    _league?.Dispose();
}
```

Here, `example.rules` must have called `RegisterMod` itself. Its minimum acceptable local version is `1.2.0`. TCAMP also compares the exact registered versions between peers. A host with `1.3.0` and a client with `1.4.0` can each meet the local minimum and still disagree at lobby admission.

Run `ReportRequirements` after plugins have had a chance to register, for example in Unity's `Start`. TCAMP checks the requirements again before hosting or joining. `GetModIssues()` reports local requirements. It cannot list the files installed on a remote machine.

Keep IDs, version components and fingerprints consistent across machines. A fingerprint should describe a fixed rule such as `timed-rounds-v3`. A local folder path, timestamp or display preference can make otherwise compatible installations disagree. For options that the host can change in a lobby, use a synced lobby choice.

### Registration lifetime

Register recurring features once per plugin instance. Subscribe to session events to reset temporary work such as timers. If you register a new handler every time someone joins, one message can eventually trigger several copies of the same handler.

Keep each returned handle. Dispose it when unloading the feature. Unsubscribe named handlers from static events in `OnDestroy`. Disposing a synced handle releases its registration. The shared property can still exist for the rest of its scope. To reset a running game rule, explicitly set its intended value.

## Share values and player preferences

A `SyncedValue<T>` behaves like a small shared setting. Read `Value` when you first draw a panel and listen to `OnChanged` for subsequent changes. Subscribing does not immediately replay the existing value.

### One host value for everyone

This counter belongs to the current mission. The host calls `RecordCheckpoint` after verifying an actual crossing. A client can use `ShowCheckpoints` to draw the value it receives.

```csharp
private SyncedValue<int> _checkpoints;

private void RegisterCheckpoints()
{
    _checkpoints = TcampApi.RegisterSyncedValue(
        "example.route.checkpoints", defaultValue: 0,
        authority: Authority.Host, scope: SyncScope.Match);

    _checkpoints.OnChanged += ShowCheckpoints;
    ShowCheckpoints(_checkpoints.Value);
}

private void RecordCheckpoint()
{
    if (!TcampApi.IsHost || TcampApi.Phase != TcampPhase.InGame)
        return;

    int current = _checkpoints.Value;
    if (current < 10 && !_checkpoints.TrySet(current + 1))
        Logger.LogWarning("Could not update the checkpoint count");
}

private void ShowCheckpoints(int count)
{
    Logger.LogInfo($"Checkpoints reached {count} / 10");
}

private void UnregisterCheckpoints()
{
    if (_checkpoints == null) return;
    _checkpoints.OnChanged -= ShowCheckpoints;
    _checkpoints.Dispose();
}
```

`Authority.Host` and `SyncScope.Match` are the defaults for `RegisterSyncedValue`. Host authority also supports `Session` for a value that should survive more than one mission in the lobby. Use the objective API below if you also need a completion event.

### One value per player

`Authority.Owner` gives each player a separate entry. Owners may use all four scopes. The host associates each client update with its sender. For example, let each player choose whether to appear in a formation list.

```csharp
private SyncedValue<bool> _inFormation;

private void RegisterFormation()
{
    _inFormation = TcampApi.RegisterSyncedValue(
        "example.formation.optin", false,
        Authority.Owner, SyncScope.Session);
}

private bool RequestFormationMembership(bool join)
{
    return _inFormation.TrySet(join);
}

private bool IsInFormation(ulong peerId)
{
    return TcampApi.TryGetPlayer(peerId, out var player)
        && player.IsConnected
        && _inFormation.GetForPeer(peerId);
}

private void UnregisterFormation()
{
    _inFormation?.Dispose();
}
```

- `_inFormation.Value` is this player's last host-confirmed value. A client can still see the previous value immediately after `TrySet`.
- `_inFormation.OnChanged` describes this player's value. To refresh a roster when another player changes, listen to `OnPlayerPropertyChanged` and read `GetForPeer(peerId)` again.
- A missing value reads as the declared default. A default of `false` can mean “has not chosen yet” or “chose no.” Use a three-state value if the distinction matters.
- A player preference is a claim by that player. Check host-side game state before granting points or performing a gameplay action.

### Types, IDs and updates

Supported types are `bool`, `int`, `long`, finite `float` and `double`, and non-null `string`. Empty typed strings are valid. Lists, custom classes and enums are unsupported. You can represent a short list of options with an integer index and validate the index when reading it.

The encoded value must fit in 256 UTF-8 bytes **including the type and scope information**. A string containing 256 visible characters may exceed the limit. A bad default or unsupported type fails at registration. An oversized update or a non-finite number makes `TrySet` return `false`.

Use the same ID, type, authority, scope and default on every peer. Register a given ID only once per scope, even across different authorities. A lobby choice uses a host session value and an objective uses a host match value, so they share those namespaces and limits. Avoid the internal `tcamp.rules` selector ID.

Repeatedly writing the same value will not produce a fresh `OnChanged` event. A reset to the default can produce one. If packets arrive out of order, TCAMP can request a fresh host snapshot. Treat change callbacks as a reason to refresh a display. A snapshot cannot tell you how many individual actions led to that value.

### Raw string properties

Use the string API when your plugin needs to enumerate keys or remove individual entries. For fixed fields, typed values usually require less validation.

| Operation | Player-owned property | Host-owned property |
| --- | --- | --- |
| Write | `SetLocalPlayerProperty(key, value)` | `HostSetMatchProperty(key, value)` |
| Read one | `TryGetPlayerProperty(peerId, key, out value)` | `TryGetMatchProperty(key, out value)` |
| Read all | `GetPlayerProperties(peerId, destination)` | `GetMatchProperties(destination)` |
| Observe | `OnPlayerPropertyChanged(peerId, key, value)` | `OnMatchPropertyChanged(key, value)` |

Pass a reusable `Dictionary<string, string>` to the read-all methods. TCAMP clears and fills it. Writing `null` or an empty **raw** string removes a property. The removal event carries `null`. The `tc.` prefix belongs to the typed API. Ignore those entries when enumerating your own raw properties.

Despite the word “Match” in their names, raw host properties live for the whole session. Use a typed `Match` value when the item must expire on return to the lobby. Player properties survive a reserved disconnect and are cleared on final departure. Other peers can read synchronized properties, so keep private information out of them.

## Send a custom message

Use a channel for an action that happens once. Here a client asks for a **radio check** and the host sends a reply to that client. A pilot who joins later does not need the old exchange.

Both installations register the same ID, scope and handler. The first byte in this example identifies the request or reply. Reject unknown lengths and values before doing any work.

```csharp
private const string Radio = "example.radio.check";
private const byte Check = 1;
private const byte Reply = 2;
private IDisposable _radioChannel;

private void RegisterRadio()
{
    _radioChannel = TcampApi.RegisterChannel(
        Radio, ReceiveRadio, SyncScope.AircraftLife);
}

// Call from a local UI action during flight.
private void RequestRadioCheck()
{
    if (TcampApi.IsHost)
    {
        TcampApi.ShowHudMessage("You are the radio host");
        return;
    }

    if (!TcampApi.SendToHost(Radio, new byte[] { Check }))
        Logger.LogWarning("Radio check could not be sent");
}

private void ReceiveRadio(ulong sender, byte[] payload)
{
    if (payload.Length != 1) return;

    if (TcampApi.IsHost)
    {
        if (payload[0] != Check) return;
        if (!TcampApi.TryGetPlayer(sender, out var pilot) || !pilot.IsAlive)
            return;

        if (!TcampApi.SendToPeer(sender, Radio, new byte[] { Reply }))
            Logger.LogWarning($"Radio reply could not reach peer {sender}");
    }
    else if (payload[0] == Reply)
    {
        TcampApi.ShowHudMessage("Radio check received");
    }
}

private void UnregisterRadio()
{
    _radioChannel?.Dispose();
}
```

If the client respawns before the host receives the request, the request expires. If the host sends its reply and the client then respawns before it arrives, the reply expires too. This is why the example uses `AircraftLife`. Use `Match` for a message that should reach the same player after a respawn.

### Choose the destination

| Method | Sender and destination | Available scopes |
| --- | --- | --- |
| `SendToHost(channelId, payload, reliable)` | Client to host | All four |
| `SendToPeer(targetPeerId, channelId, payload, reliable)` | Host to a connected client. A client can only address the host. | All four |
| `Broadcast(channelId, payload, exceptPeerId, reliable)` | Host to clients, optionally skipping one peer | Session and Match |

`reliable` defaults to `true`. `exceptPeerId` defaults to `null`. A broadcast does not call the host's own handler. To show something to everyone, update the host's local UI as well. Named messages have no built-in client-to-client forwarding.

For aircraft and loadout scopes, the **client end of the connection** identifies the subject. A host reply to peer 2 is scoped to peer 2's aircraft. To describe another player, define that separately in your payload and validate it against the current roster.

### Design a message that can fail safely

- Register the channel on both ends before sending. Several handlers can share an ID if they agree on scope. Every registered handler can run for the same message.
- Trust the handler's `sender` for identity. A player ID written inside the payload is just data.
- Validate the sender's eligibility, the current phase, lengths and permitted values on the host. TCAMP checks the envelope. Only your plugin knows what the bytes mean.
- Send a reply for actions where the caller needs a decision. Keep UI responsive if the other plugin is missing or the message expires.
- Reliable messages can arrive out of order. If ordering matters, use a synced value or add a sequence number and ignore older updates within the same scope. Design repeated requests to have a safe outcome.
- Use `reliable: false` only for short-lived hints that can be lost. The API payload limit is an upper bound. Transport limits can be smaller for unreliable messages.

## Add lobby controls and HUD messages

### Choose a control

| Control | Who can interact | How the value reaches other peers |
| --- | --- | --- |
| `RegisterLobbyChoice` | Host in the hosting lobby | TCAMP shares the selected index automatically. |
| `RegisterLobbySettingAction` | Host clicks a custom Mission Settings row. Clients read it. | Your callback updates a synced value or host property. |
| `RegisterLobbyAircraftAction` | Each player in their own aircraft card | Local by default. Use an owner value to share a selection. |

A lobby choice requires a label, at least two nonblank entries and a valid zero-based default index. Read `Index` or `Selected` and subscribe to `OnChanged(int index)`. `HostSelect(index)` returns `false` for an invalid index, a client or an attempt outside the hosting lobby.

### Add a local aircraft button

The following button toggles a local preference for an aircraft details panel. It only changes the label and preference. Your panel can read `_showDetails` when deciding what to draw.

```csharp
private IDisposable _detailsButton;
private bool _showDetails;

private void RegisterDetailsButton()
{
    _detailsButton = TcampApi.RegisterLobbyAircraftAction(
        new TcampLobbyAction
        {
            Id = "example.details.toggle",
            Label = "AIRCRAFT DETAILS",
            Order = 20,
            IsVisible = name => !string.IsNullOrEmpty(name),
            GetButtonText = name => _showDetails ? "ON" : "OFF",
            OnClick = (root, name) =>
            {
                _showDetails = !_showDetails;
                TcampApi.RefreshLobbyUi();
            }
        });
}

private void UnregisterDetailsButton()
{
    _detailsButton?.Dispose();
}
```

`root` is the lobby's Unity `Transform`. The second argument is the selected aircraft name. Treat both as current for that click. The lobby can rebuild its controls, so avoid retaining references to a previous screen.

A `TcampLobbySettingAction` uses `IsVisible()`, `GetValueText()` and `OnHostClick(root)`. Use this when you need custom formatting or a selector more complex than cycling through choices. Both row types require a nonblank `Id` and a click handler. Lower `Order` values appear first, with IDs breaking ties.

Keep visibility and label callbacks free of side effects. They may run repeatedly during a redraw. Use `RefreshLobbyUi()` after a local-only change. Shared host property changes already request a refresh in the lobby.

### Show a message in flight

`ShowHudMessage(message, durationSeconds: 4.5f, missionChannel: false)` displays a message on the **local installation**. Set `missionChannel` to `true` for the mission feed. The API trims whitespace, limits the text to 160 characters and clamps the duration to 1–15 seconds. A blank message or an unavailable native feed can return `false`.

For a team-wide update, let each peer draw the same confirmed progress. Sending a separate HUD packet as well can show the same message twice.

## Create a game mode and an objective

`RegisterGameMode` adds a rule set to the lobby's **CUSTOM RULES** selector. TCAMP continues to run the native free-for-all, team or campaign mode, including its spawning, teams and score handling. Your plugin defines the extra rules. A registration by itself does not create a map, change the flight model or end a mission.

The host cycles through **OFF** and registered rule sets in ID order. Only one custom rule set can be selected at a time. Use `TcampApi.SelectedRuleSet` to read the current selection. It can be `null`.

### Example with a shared finish line

Assume the host already has a way to verify a checkpoint crossing. Call `CountVerifiedCrossing` once for each crossing your rules accept. This example keeps one shared counter and awards the finishing player 50 points.

```csharp
private TcampRuleSet _race;
private TcampObjective _laps;

private void RegisterRace()
{
    _race = TcampApi.RegisterGameMode("example.race", "Team relay");
    _laps = TcampApi.RegisterObjective("example.race.laps", goal: 3, mode: _race);
    _race.OnHostMatchStarted += RaceStarted;
    _laps.OnChanged += DrawLapCount;
    _laps.OnHostCompleted += AwardFinish;
}

private void RaceStarted(uint matchId)
{
    Logger.LogInfo($"Team relay started in match {matchId}");
}

private bool CountVerifiedCrossing(ulong peerId)
{
    return TcampApi.Phase == TcampPhase.InGame && _laps.HostAdvance(peerId);
}

private void DrawLapCount(int progress)
{
    if (_race.IsSelected && progress > 0)
        TcampApi.ShowHudMessage($"Team relay  {progress} / {_laps.Goal}");
}

private void AwardFinish(ulong peerId)
{
    if (!TcampApi.HostAwardPoints(peerId, 50, "Team relay"))
        Logger.LogWarning($"The finish bonus failed for peer {peerId}");
}

private void UnregisterRace()
{
    _laps?.Dispose();
    _race?.Dispose();
}
```

The registration handles own these instance callbacks and clear them on disposal. For static `TcampApi` events, unsubscribe explicitly as shown in Rally Point.

### How progress and points work

- A `TcampRuleSet` exposes `Id`, `Label`, `IsSelected`, `HostSelect()` and `OnHostMatchStarted(uint matchId)`. The start event runs on the host for the selected rule set. The world may still be loading.
- A `TcampObjective` exposes `Goal`, `Progress`, `Complete`, `OnChanged(int progress)` and `OnHostCompleted(ulong peerId)`. You can omit `mode` to make an objective independent of the custom rules selector.
- `HostAdvance(peerId, amount: 1)` requires a host, an active match, a connected player and a positive amount. A mode-bound objective also requires that mode to be selected. It clamps progress to the goal and refuses further advances once complete.
- If a player contributes twice, both calls count. Your crossing detector must decide when a new crossing actually happened. Calling `HostAdvance` every frame while a player stays inside a zone would finish the objective almost immediately.
- `OnHostCompleted` fires on the host when an accepted advance reaches the goal. Restoring an already complete objective from a snapshot does not replay this event. `OnChanged` can run as a client receives that snapshot.
- `HostAwardPoints(peerId, delta, label, showInFeed: true)` adds a signed point change to TCAMP's official score. A negative delta deducts points. A zero delta fails. Labels are trimmed and limited to 64 characters. Use `showInFeed: false` to suppress the feed entry.

An objective can finish even if a separate call to award points fails. Check the return value. If each player needs their own finish line, a single `TcampObjective` is the wrong shape. Decide on a per-player design that keeps scoring decisions on the host.

## Read the session and roster

A **snapshot** is a copy of what TCAMP knows at one moment. Keeping one in a field does not make it update. Read it again when the UI opens, an event arrives or you need to validate an action.

### Session checks

| Member | What to use it for |
| --- | --- |
| `TcampApi.InSession` | Check whether a multiplayer session exists. This can be true while the client is still joining. |
| `IsHost` | Gate decisions that change the official game state. The host runs the player-facing parts of a plugin too. |
| `IsWorldActive` | Check whether TCAMP's replicated world is active. An individual aircraft can still be awaiting restoration. |
| `SessionId`, `MatchId`, `LocalPeerId` | Identify the current group, round and local participant. A zero ID is unavailable or unassigned. |
| `Phase` | Read the current `TcampPhase`. Use this to decide whether a feature belongs on the current screen. |
| `GameMode`, `MapName`, `TeamCount` | Read the native mode and map settings. Native modes are `FreeForAll`, `TeamDogfight` and `CampaignPvE`. |
| `GetHostTime()` | Get the synchronized simulation clock in seconds. It returns zero outside an active world. |
| `RoundTripSeconds` | Get the estimated client round trip in seconds. The host and inactive worlds report zero. Multiply by 1,000 for milliseconds. |

`TryGetMatchInfo(out TcampMatchSnapshot match)` works in the lobby too. It includes `SessionId`, `MatchId`, `Phase`, `GameMode`, `MapName`, `HostName`, `TeamCount`, `MaxPlayers`, `PlayerCount`, `CollisionsEnabled`, `AllowMidSessionJoin`, `CampaignDisplayName` and `CampaignMissionDisplayName`.

### Player checks

Use `TryGetLocalPlayer(out var me)` for the local pilot and `TryGetPlayer(peerId, out var player)` for another roster entry. Check the Boolean before using the output. Use `PeerId` as the key within the session. Names can repeat.

| `TcampPlayerSnapshot` fields | Meaning |
| --- | --- |
| `PeerId`, `PlayerName`, `TeamId`, `IsHost`, `IsLocal` | Identity and team |
| `IsConnected`, `IsReady`, `IsAlive` | Separate connection, lobby and flight states |
| `SelectedAircraft`, `SelectedLoadout`, `SelectedAirfield` | The player's selections. Use an aircraft snapshot to inspect what is currently replicated. |
| `LifeId`, `LoadoutEpoch`, `Aircraft` | The life and loadout identifiers, plus the complete `TcampAircraftId` for requests |
| `Kills`, `Deaths`, `Assists`, `Points` | Official totals as of this snapshot |

Use `GetPlayers` to fill a list. Add `using System.Collections.Generic;` to this example. Reuse the list across refreshes. TCAMP clears it each time.

```csharp
private readonly List<TcampPlayerSnapshot> _roster =
    new List<TcampPlayerSnapshot>();

private void PrintRoster()
{
    TcampApi.GetPlayers(_roster);
    foreach (var pilot in _roster)
    {
        string status = !pilot.IsConnected ? "Disconnected"
            : pilot.IsAlive ? "Flying" : "On roster";
        Logger.LogInfo($"{pilot.PlayerName}  {status}  {pilot.Points} points");
    }
}
```

Use `ArePlayersFriendly(peerA, peerB)` for team checks. `GetTeamKills(teamId)` and `GetTeamPoints(teamId)` accept team IDs 1–4 and return zero if the score tracker or team is unavailable. To redraw a scoreboard, read these totals and player snapshots after `OnScoresChanged`. Adding up local feed notifications can double-count events after a reconnect.

## Handle lifecycle events

Subscribe with `+=` and remove the same method with `-=`. Events describe **changes observed by this installation**. A newly loaded plugin should also query the current state because earlier events may already have happened.

### Session and match events

| `TcampApi` event | When to use it |
| --- | --- |
| `OnSessionStarted(ulong sessionId)` | Initialize per-session data once an ID is available. |
| `OnSessionEnded()` | Clear local caches, timers and any pending UI for that session. |
| `OnPeerJoined(ulong peerId)` | A roster entry was added. Its aircraft may not exist yet. |
| `OnPeerDisconnected(ulong peerId)` | An observed player went offline while their roster entry remained. Pause work tied to the connection. |
| `OnPeerReconnected(ulong peerId)` | A reserved player returned. The returning client also gets a local event. Read current state again. |
| `OnPeerLeft(ulong peerId)` | A roster entry was removed. Discard that player's temporary state. |
| `OnMatchChanged(uint matchId)` | A new active match was observed. Prepare mission-specific work. |
| `OnMatchEnded(uint matchId)` | A match ended or was replaced. Cancel its pending operations. |
| `OnPhaseChanged(TcampPhase previous, TcampPhase current)` | Change UI when the local game moves between phases. |

A typical start goes from `Lobby` to `Loading`, `Spawning` and `InGame`. A late join can pass through `CatchingUp` while the host keeps flying. A new life can pass through `Respawning`. Leaving the session returns to `Disconnected`. Code each handler for the state it receives instead of requiring every intermediate step.

### Aircraft life or Unity object?

Pick the event based on what you want to initialize. A per-life timer and a visual attached to a specific GameObject have different lifetimes.

| Event | What happened |
| --- | --- |
| `OnAircraftLifeStarted(TcampPlayerSnapshot player)` | First observed live aircraft for this player in the match, including each later life |
| `OnAircraftRespawned(TcampPlayerSnapshot player)` | A later live life was observed for a player who already had one in this match |
| `OnAircraftRearmed(TcampPlayerSnapshot player)` | The loadout epoch changed within the same life. Belt changes can also trigger this. |
| `OnBeforePlayerAircraftSpawn(TcampAircraftSpawnContext context)` | TCAMP is about to try to create a player aircraft object. |
| `OnAfterPlayerAircraftSpawn(context, aircraft)` | A spawn attempt finished. Check for a null `UniAircraft` before using it. |
| `OnPlayerAircraftDespawning(context, aircraft)` | Release references or visual effects attached to this specific object. |

A respawn can raise **both** life-started and respawned events. Subscribe to life-started alone for logic that should run once for every life. A repair can trigger new object callbacks while keeping the same life. A failed spawn followed by a fallback can also generate several attempts.

`TcampAircraftSpawnContext` contains `PeerId`, `AircraftType`, `IsLocal`, `IsSameLifeRebuild` and `LifeId`. If an old wreck disappears after the pilot has respawned, use the callback's object and life ID when cleaning up. Looking up the pilot by ID alone could remove effects from their new aircraft.

### Gameplay and score events

| Event | Useful fields on the argument |
| --- | --- |
| `OnPlayerKillOrDeath(TcampKillEvent e)` | `KillerPeerId`, `VictimPeerId`, `KillerName`, `VictimName`, `WeaponName`, `IsFriendlyFire`, `IsEjection`, `IsSelfOrEnvironment`, `PointsDelta`, `VictimPointsDelta` |
| `OnCampaignEntityKilled(TcampCampaignKillEvent e)` | `KillerPeerId`, `EntityId`, `VictimName`, `WeaponName`, `TargetTypeCode` |
| `OnLocalDamageReceived(TcampLocalDamageEvent e)` | `AttackerPeerId` and `WeaponName` for a confirmed hit on the local aircraft |
| `OnPointsAwarded(TcampPointsEvent e)` | `PeerId`, `PlayerName`, signed `PointsDelta` and `Label` |
| `OnScoresChanged()` | No argument. Read the latest totals. |

A killer or attacker ID can be zero when there is no credited player. Check the ID before looking up a player. Avoid awarding more points unconditionally inside `OnPointsAwarded`. The new award can itself generate another points event.

## Read aircraft and request changes

### Read a replicated snapshot

`TryGetAircraftSnapshot(peerId, out var aircraft)` requires a connected player, a living current aircraft and a matching world record. It may return `false` during loading, after a death or while a replica is catching up. Leave the panel in a waiting state and check again after the appropriate lifecycle event.

```csharp
private string DescribeAircraft(ulong peerId)
{
    if (!TcampApi.TryGetAircraftSnapshot(peerId, out var aircraft))
        return "Aircraft information pending";

    string damage = aircraft.HasDamageSnapshot
        ? $"{aircraft.Damage.Count} parts reported"
        : "Damage information pending";

    return $"{aircraft.Aircraft} / {aircraft.Loadout} / {damage}";
}
```

| `TcampAircraftSnapshot` fields | How to interpret them |
| --- | --- |
| `Id`, `Version` | The scoped aircraft identity and the version of its replicated aircraft record |
| `Aircraft`, `Loadout`, `AmmoBelt` | Names from the current record |
| `GunAmmo`, `Flares`, `Chaff` | Reported counts. A value of `-1` means unavailable. |
| `Stores` | Read-only `TcampStore` entries with `Station`, `Type` and `Count` |
| `HasStoreReserves`, `StoreReserves` | Whether the host has initialized a reserve budget and how much remains by type |
| `HasDamageSnapshot`, `Damage` | Whether a matching damage record exists and its read-only `TcampDamagePart` entries with `Key`, `HitPoints`, `Destroyed` and `Detached` |

An empty damage collection with `HasDamageSnapshot == false` means no matching data has arrived. It does not prove that the aircraft is undamaged. These collections are copies. Refresh a panel when necessary rather than creating a snapshot for every aircraft every frame.

### Ask the host for local airfield service

For a player pressing a service button, use `RequestAirfieldRepair`. It targets the local player's aircraft and follows TCAMP's normal multiplayer eligibility checks.

```csharp
private bool _servicePending;

private void RequestService()
{
    if (_servicePending) return;
    _servicePending = true;

    if (!TcampApi.RequestAirfieldRepair(ServiceResult))
        _servicePending = false;
}

private void ServiceResult(bool approved, string message)
{
    _servicePending = false;
    if (!approved) Logger.LogWarning(message);
    TcampApi.ShowHudMessage(message);
}
```

The callback can run immediately, including on failure. This is why the example sets `_servicePending` before calling TCAMP. A successful submission still needs a decision. A successful callback reports approval, and a same-life rebuild may still be underway.

The host checks the current aircraft and loadout, airfield presence, weight on wheels, speed below 1 m/s, throttle below 5%, and a need for repairs or fuel. There is a three-second cooldown. A pending request can time out after five seconds or be cancelled when the life or loadout changes. Display the returned reason so the player knows what happened.

### Make a host-only change

For a host-controlled game rule, capture `player.Aircraft` or `aircraft.Id` **at the moment the rule selects its target**. `TcampAircraftId` carries `SessionId`, `MatchId`, `PeerId`, `LifeId` and `LoadoutEpoch`. A saved identity allows TCAMP to reject a late operation after any of those change.

```csharp
private TcampAircraftId? _scheduledRepair;

private void ScheduleRuleRepair(ulong peerId)
{
    if (TcampApi.IsHost &&
        TcampApi.TryGetAircraftSnapshot(peerId, out var aircraft))
        _scheduledRepair = aircraft.Id;
}

private void ApplyScheduledRepair()
{
    if (!_scheduledRepair.HasValue) return;

    TcampAircraftId original = _scheduledRepair.Value;
    _scheduledRepair = null;
    var result = TcampApi.HostRepairAircraft(original);

    if (result != TcampRequestResult.Success)
        Logger.LogWarning($"Scheduled repair ended with {result}");
}
```

This is a one-slot example. Call `ApplyScheduledRepair` from the host rule that owns the delay. Clear unused work at match end. Never look up a fresh aircraft ID just to retry a stale operation. That would silently redirect it to a different aircraft or loadout.

| Host operation | Meaning |
| --- | --- |
| `HostRepairAircraft(id, allowStructuralRebuild: true)` | Apply a host-authorized repair to the current living aircraft. This is separate from the local airfield request. |
| `HostSetAmmo(id, gunAmmo, flares, chaff)` | Set one or more nonnegative counts. Omitted nullable arguments leave those counters unchanged. |
| `HostInitializeStoreReserves(id, totals)` | Initialize finite totals by store type once for the current loadout. Include the starting load in the totals. |
| `HostRefillStation(id, stationNumber, desiredCount)` | Request an absolute station count, subject to capacity and remaining reserves. Read back the actual count. |
| `HostApplyDamage(id, damageAmount, attackerPeerId, weaponName)` | Apply a positive game damage amount through TCAMP's normal attribution and replication. The optional attacker defaults to zero and the label defaults to `"Mod"`. |

Any peer can call `TryGetStoreReserves(id, destination)` with a reusable `Dictionary<string, int>`. The host tracks a shared balance per type. For example, a total of six including an initial load of four leaves two in reserve. A belt change preserves that balance even though the epoch changes. A full rearm starts a new budget.

### Interpret every request result

| `TcampRequestResult` | What your plugin should do |
| --- | --- |
| `Success` | Continue. Read the new state if the exact outcome matters. |
| `NoSession`, `NotHost` | Stop. The local installation cannot perform this host operation. |
| `StaleSession`, `StaleMatch` | Discard work left over from another lobby or round. |
| `UnknownPlayer`, `Disconnected` | Refresh the roster. Cancel pending work for the unavailable player. |
| `StaleLife`, `StaleLoadout` | Discard the old request. Require a new decision for the new identity. |
| `NotAlive` | Wait for a new life before considering a new action. |
| `WorldUnavailable`, `Restoring` | Wait for a current record or completion of restoration. Recheck the original intent before retrying. |
| `InvalidArgument` | Check values, ranges and required parameters. |
| `UnknownStation` | Read the current snapshot and check the station exists on that loadout. |
| `NoReserve` | The shared balance cannot fund the requested increase. |
| `AlreadyInitialized` | Read the existing budget. A second initialization is refused. |
| `NativeRejected` | The game adapter declined or could not apply the operation. Inspect the log and current snapshot before deciding what to do. |

## Work with Unity objects and positions

Use snapshots for data. Reach for a Unity object when you need something in the scene, such as the transform for a local nameplate. The replicated record may arrive before Unity has finished creating the object.

If a plugin mentions native game types, add a reference to `Assembly-CSharp.dll` from `Arena_Data/Managed`, using the same `Private="false"` pattern as the other game references. The relevant types are `Falcon.UniversalAircraft.UniAircraft`, `Falcon.Targeting.Target` and `Falcon.Vehicles.JVehicle2`. Add any further game assembly references required by the native types your plugin uses.

| Task | Helpers |
| --- | --- |
| Identify a player object | `IsPlayerAircraft(aircraft)`, `IsRemotePlayerAircraft(aircraft)`, `IsPlayerTarget(target)` |
| Map between an aircraft and its owner | `GetOwnerPeerId(aircraft)` returns zero if unresolved. `GetPlayerAircraft(peerId)` can return null. |
| List living pilots' objects or positions | `GetLivingPlayerAircraft(list)`, `GetLivingPlayerPositions(list)` |
| Identify campaign AI | `IsCampaignAiAircraft(aircraft)`, `IsCampaignAiVehicle(vehicle)`, `IsCampaignAiTarget(target)` |
| Find a tracked entity | `TryGetCampaignEntityId(target, out uint id)`, `GetCampaignAiAircraft(id)`, `GetCampaignAiVehicle(id)` |
| Enumerate tracked campaign objects | `GetLivingCampaignAiAircraft(list)`, `GetLivingCampaignAiVehicles(list)` |

Pass a list of the appropriate object type to each collection helper. TCAMP clears and fills it. The position helper caches local `Vector3` positions for the frame. The points alone carry no peer IDs. If a label needs to follow a specific pilot, resolve the object by that pilot's ID.

### Put a marker in the same place on two screens

The game's **floating origin** lets the local scene move as the player travels. Two players can see the same building at different local Unity coordinates. Convert to shared world coordinates before saving or sending a position, then convert back on the receiving installation.

Add `using UnityEngine;` for this example.

```csharp
private bool CaptureMarker(Vector3 scenePosition,
    out double x, out double y, out double z)
{
    return TcampApi.LocalToWorldPosition(scenePosition, out x, out y, out z);
}

private bool PlaceMarker(Transform marker, double x, double y, double z)
{
    if (marker == null) return false;
    if (!TcampApi.WorldToLocalPosition(x, y, z, out var scenePosition))
        return false;

    marker.position = scenePosition;
    return true;
}
```

Keep all three world coordinates as `double` values. If the marker persists across origin shifts, keep its world position and convert again when needed. These helpers only convert coordinates. Your plugin chooses how to store or transmit them. When no origin service is bound, the helpers fall back to the supplied coordinates, so a successful conversion alone does not prove that a shared world is active.

### Avoid duplicate effects

A Harmony patch may see the same effect while TCAMP is applying an update from the host. Before emitting another notification or sound from that patch, check the applicable flag.

| Flag | TCAMP is currently… |
| --- | --- |
| `IsApplyingNetworkDamage` | Applying replicated damage to a game object |
| `IsMaterializingReplica` | Creating a replicated munition object |
| `IsApplyingStoreRefill` | Applying a host-approved station refill |

Use these flags to skip your own duplicate side effect. Leave TCAMP's original processing intact. For most displays, subscribing to the public events is enough.

## Monitor Mod Sync and diagnostics

### Show download progress

Read `TcampApi.ModTransfer` for the current local status. Subscribe to `OnModTransferChanged(ModTransferProgress progress)` for updates. If the UI opens halfway through a transfer, draw the current status first.

```csharp
private string FormatTransfer(ModTransferProgress progress)
{
    if (progress.Stage != ModTransferStage.Downloading)
        return progress.Stage.ToString();

    if (progress.TotalBytes <= 0) return "Checking download size";

    double percent = 100.0 * progress.CompletedBytes / progress.TotalBytes;
    double mib = progress.BytesPerSecond / (1024.0 * 1024.0);
    string eta = progress.SecondsRemaining is double seconds
        ? $"{Math.Ceiling(seconds)} s left"
        : "Estimating time";

    return $"{percent:F0}%  {mib:F1} MiB/s  {eta}";
}
```

| `ModTransferStage` | What the player is waiting for |
| --- | --- |
| `Idle` | No active local preparation to display |
| `Checking` | TCAMP is checking its cache, missing content and available space. |
| `Downloading` | Missing content is being received and written. |
| `Verifying` | TCAMP is checking and preparing the complete lobby profile. |
| `Prepared` | The profile is ready for restart and rejoin. The game still has to load and verify it. |
| `Cancelled`, `Failed` | This attempt has stopped. Clear any running estimate. |

`TotalBytes` counts missing content. `CompletedBytes` counts verified writes. `EncodedBytes` counts encoded payload bytes and excludes headers and retransmissions. `BytesPerSecond` measures completed content per second, so compression can make it exceed the network's byte rate. `SecondsRemaining` is nullable and estimates only the download portion.

A fully cached profile can go straight from checking to verification with zero bytes downloaded. Never divide by zero or wait for a download event before accepting a later stage. Let TCAMP decide when a player has actually finished joining.

### Diagnose a quiet plugin

Log a snapshot when investigating a problem. Avoid writing the same information every frame.

```csharp
private void LogNetworkStatus()
{
    var d = TcampApi.GetDiagnostics();
    Logger.LogInfo($"Phase {TcampApi.Phase}, host {TcampApi.IsHost}, " +
        $"mods {d.RegisteredMods}, channels {d.Channels}, values {d.SyncedValues}");
    Logger.LogInfo($"Messages delivered {d.MessagesDelivered}, " +
        $"rejected {d.MessagesRejected}, handler errors {d.HandlerErrors}");
    Logger.LogInfo($"Property revision {d.PropertyRevision}, " +
        $"waiting for snapshot {d.WaitingForSnapshot}");
}
```

These counters cover the local TCAMP API across plugins. They are not per-plugin statistics.

- `RegisteredMods` counts gameplay registrations. `Channels` counts distinct channel IDs. `SyncedValues` includes the typed values used by lobby choices, rules and objectives.
- `MessagesDelivered` counts incoming messages dispatched to handlers. `MessagesRejected` includes malformed, stale, rate-limited and unregistered traffic. `HandlerErrors` counts exceptions inside channel handlers. A message can be delivered and still produce a handler error.
- `PropertyRevision` tracks the host property updates applied locally. `WaitingForSnapshot` means the client is waiting for its initial state or recovering missing updates. It can be normal during joining.
- Channel counters reset when a new session binds. Plugin registrations can survive many sessions. Check the BepInEx log for exceptions from other event subscribers.

## Troubleshoot a plugin

| Symptom | First thing to check |
| --- | --- |
| The project cannot resolve `TcampApi` | Verify the path to the correct `TCAMP.dll` and import `TCAMultiplayer.Api`. The file name and namespace differ. |
| The build succeeds but the plugin does not appear | Check the BepInEx log for the plugin ID, missing references or loader dependencies. Check for two copies of the same plugin. |
| A lobby reports a version mismatch | Compare TCAMP builds, registered plugin IDs, exact version components and fingerprints. Run `GetModIssues()` on each installation. |
| A lobby setting shows different text on two PCs | Compare the choice arrays, their order and the default index. TCAMP shares the index. |
| A value is always the default | Check scope, current phase, authority, matching ID and type, then check `WaitingForSnapshot`. |
| A change handler runs twice | Look for repeated registrations or subscriptions on every match start. Check whether you subscribed to both life-started and respawned. |
| The host sees an update but a late joiner misses it | If the information must persist, use a synced value. A one-time channel message has no history. |
| A send returns `false` | Check that the sender registered the channel, has a valid destination and is in the required scope. Check the payload size. |
| A send returns `true` but nothing happens | Inspect the receiver's message counters. Confirm the channel ID and scope on both ends. Check whether the aircraft changed in transit. |
| A player is present but has no Unity aircraft | Check `IsConnected`, `IsAlive` and the game phase. Wait for a successful spawn callback before attaching anything. |
| A reconnect gives the wrong score | Read restored player and team totals. Check that only the host grants points and no display event adds them again. |
| The progress bar reaches 100% before the lobby opens | Download, profile verification, restart and native loading are separate steps. Show the current transfer stage. |

## Test before sharing

Use matching builds and separate test installations. For automated game checks in this repository, follow the [headless runtime probe instructions](../tools/TCAMP.RuntimeProbe/README.md). Keep test copies isolated from user input, sound, personal mods and saves.

| Scenario | Expected result |
| --- | --- |
| Host creates a lobby before a client joins | The client receives the latest choices without the host touching them again. |
| A client tries to change a host setting | The host value remains unchanged. |
| A player disconnects and returns to a surviving aircraft | Current properties and official scores recover without awarding anything twice. |
| A request arrives after a rearm or respawn | Expired requests have no effect on the replacement loadout or aircraft. |
| A player returns to the lobby and starts another mission | Session settings remain. Match progress resets. Event handlers still run once. |
| A profile is already cached | The UI handles zero missing bytes and waits for actual verification. |
| A required plugin is missing or outdated | The local requirement check or lobby version check explains why the group cannot start together. |

To run the focused automated tests from the repository root with local references in place, use the following command. These tests exercise TCAMP's API and transfer logic. Test your own plugin's callbacks separately.

```powershell
dotnet test .\tests\TCAMP.Tests.csproj -c Release --filter "FullyQualifiedName~ModApiV2Tests|FullyQualifiedName~ModdingApiTests|FullyQualifiedName~ModSyncTransferTests"
```

## Limits and source reference

Use short, stable, case-sensitive IDs made from ASCII letters, digits, dots, underscores, hyphens and colons. Use a plugin-specific prefix to avoid collisions.

| Item | Limit in API 2 |
| --- | --- |
| Registered mod ID, game mode ID or channel ID | 1–64 characters |
| Compatibility fingerprint | 1–128 characters after trimming, with no control characters |
| Typed value, lobby choice or objective ID | 1–43 characters |
| Raw property key | 1–48 characters. The prefix `tc.` is reserved. |
| Encoded property value | 256 UTF-8 bytes including typed metadata |
| Shared host properties | 64 keys across all plugins |
| Player properties | 32 keys per player across all plugins |
| Client property requests | 32 per peer per second, including snapshot requests |
| Custom channel payload | 8,192 bytes per message |
| Incoming channel traffic | 64 messages per sender per second across all channels |
| HUD text and duration | 160 characters, 1–15 seconds |
| Score feed label | 64 characters |

### Where to look in the repository

| Question | Source |
| --- | --- |
| Which methods and events are public? | [TcampApi](../src/Api/TcampApi.cs) and [lifecycle events](../src/Api/TcampApi.Events.cs) |
| How do compatibility checks work? | [Gameplay registrations](../src/Api/TcampApi.Mods.cs) and [compatibility tags](../src/Api/ModHandshakeRegistry.cs) |
| How are values stored and restored? | [Typed values](../src/Api/SyncedValue.cs) and [property store](../src/Api/ModPropertyStore.cs) |
| Which messages can arrive? | [Scope checks](../src/Api/ModScopeStamp.cs) and [channel manager](../src/Api/ModChannelManager.cs) |
| How do lobby controls and scoring fit together? | [Lobby actions](../src/Api/ModLobbyRegistry.cs), [rules and objectives](../src/Api/TcampApi.Rules.cs) and [Flight Goals](../examples/FlightGoals/FlightGoals.cs) |
| What does an aircraft request check? | [Aircraft snapshots and results](../src/Api/TcampApi.Aircraft.cs) |
| What do transfer counters measure? | [Transfer progress](../src/Api/ModTransferProgress.cs) and [validation notes](transfer-and-api-validation.md) |
| Where are the edge cases tested? | [API tests](../tests/ModdingApiTests.cs), [scope and recovery tests](../tests/ModApiV2Tests.cs) and [transfer tests](../tests/ModSyncTransferTests.cs) |
