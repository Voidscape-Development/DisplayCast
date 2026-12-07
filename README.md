# DisplayCast

Displays NDI and OMT feeds fullscreen on any display of a Windows PC, controlled from a web interface. It runs in the
background as a tray application; each display has its own independent window that can be shown or hidden at any time.

- One borderless window per display, composited on the GPU with Direct2D. Hidden displays disconnect their receivers.
- Layouts per display: fullscreen, 2-up, 2×2, 3×3 and picture-in-picture. 3×3 requests the low-bandwidth/preview stream.
- Audio per display: pick the slot it comes from, the output device, volume and mute.
- Optional source-name labels, and a "No signal" placeholder when a source drops.
- Presets that save and recall the state of all displays.
- "Show on startup" per display, plus "Run at Windows startup" for the application itself.

## Requirements

- Windows 10/11 x64 and the [.NET 10 Desktop + ASP.NET Core runtimes](https://dotnet.microsoft.com/download/dotnet/10.0)
- The [NDI runtime](https://ndi.video/tools/) (installed with NDI Tools)

OMT needs nothing installed: it is built from source with the application. DisplayCast shows an error and exits if the
NDI runtime is missing.

## Build and run

Every push to `main` publishes a ready-to-run zip as the rolling
[nightly release](https://github.com/Voidscape-Development/DisplayCast/releases/tag/nightly).

To build locally you need the .NET 10 SDK and `clang++` on the PATH (LLVM, or Visual Studio's "C++ Clang tools"). OMT
([libomtnet](https://github.com/openmediatransport/libomtnet)) and its codec ([libvmx](https://github.com/openmediatransport/libvmx))
are git submodules and are compiled by the build:

```
git clone --recurse-submodules https://github.com/Voidscape-Development/DisplayCast
cd DisplayCast
dotnet publish -c Release -o publish
publish\DisplayCast.exe
```

Open `http://<pc-address>:8080` from any device on the network (allow it through Windows Firewall on first run), or use
*Open web interface* in the tray menu. Each web interface lists the other DisplayCasts it finds on the local network under *Other DisplayCasts*,
so you only need one address to reach them all; you can still connect to any instance by IP from there.

## Stream Deck

The nightly release includes `com.voidscape.displaycast.streamDeckPlugin` (Stream Deck 7.1+); double-click it to install.
It adds three actions:

- **Show / hide display**: toggle, show or hide one display or all of them. Lit while shown.
- **Route source**: put an NDI/OMT source (or nothing) into a slot of a display. Lit while that source is there.
- **Recall preset**: apply a saved preset.

Each key picks its DisplayCast from those the plugin finds on the LAN (the same multicast announcements, plus the
instances each reachable one lists), or one added with *Add by IP* (`192.168.1.20`, or `host:port` if not on 8080),
which every key can then use. Keys follow changes made elsewhere every 2 seconds.

To build it: `cd streamdeck && npm ci && npm run pack` (output in `streamdeck/dist`).

## Configuration

Settings live in `%AppData%\DisplayCast\config.json`. Edit while the app is closed:

| Key        | Default | Meaning                                                                                  |
|------------|---------|------------------------------------------------------------------------------------------|
| `port`     | `8080`  | Port of the web interface and API                                                        |
| `password` | `null`  | When set, the web interface and API require HTTP Basic auth (any user name, this password) |
| `name`      | `null`  | Name shown to other DisplayCasts; defaults to the PC name                                 |
| `discovery` | `true`  | Announce this instance on the LAN and list the others (UDP multicast `239.255.68.67:5368`) |

## REST API

JSON over HTTP. Every call returns the full state: `screens`, `sources`, `audioDevices`, `layouts` (name → slot rects `[x, y, w, h]` as 0–1 fractions),
`presets`, `runAtStartup`, `name` and `peers` (other instances found on the network, `{name, url}`). Screen ids are Windows display names such as `DISPLAY1`.

| Method   | Path                         | Action                                           |
|----------|------------------------------|--------------------------------------------------|
| `GET`    | `/api/state`                 | Read the current state                           |
| `PUT`    | `/api/screens/{id}`          | Change a screen; send only the fields to change  |
| `POST`   | `/api/screens/{id}/show`     | Show one screen                                  |
| `POST`   | `/api/screens/{id}/hide`     | Hide one screen                                  |
| `POST`   | `/api/show`, `/api/hide`     | Show or hide all screens                         |
| `PUT`    | `/api/settings`              | `{"runAtStartup": true}`                         |
| `POST`   | `/api/presets/{name}`        | Save the current state as a preset               |
| `POST`   | `/api/presets/{name}/apply`  | Recall a preset                                  |
| `DELETE` | `/api/presets/{name}`        | Delete a preset                                  |

Screen fields:

```json
{
  "layout": "2x2",
  "sources": ["ndi:STUDIO (Cam 1)", "omt:PC (Program)", null, null],
  "visible": true,
  "showOnStartup": true,
  "labels": false,
  "audioSlot": 0,
  "audioDevice": null,
  "volume": 1.0,
  "muted": true
}
```

`sources` is indexed by layout slot, each entry `ndi:<name>`, `omt:<name>` or `null`. `audioDevice` is an id from
`audioDevices`, or `null` for the Windows default.

```
curl -X PUT http://pc:8080/api/screens/DISPLAY1 -H "Content-Type: application/json" -d "{\"layout\":\"full\",\"sources\":[\"ndi:STUDIO (Cam 1)\"],\"visible\":true}"
```
