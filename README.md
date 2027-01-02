<p align="center"><img src="logo.png" alt="Channel Free" width="560"></p>

# Channel Free

**Your library, on the air.** Channel Free turns your Jellyfin movies and shows into live-TV channels in Jellyfin's own TV guide: shuffled sitcom reruns, a classic movie channel, Saturday-morning cartoons, a horror channel that gets spooky in October. Flip through channels like it's 2005. No contract. No hidden fees. No retention department.

- **Lightweight.** No extra containers or services. A channel only streams while someone is watching it.
- **Works in the Jellyfin apps you already use.** Roku, LG webOS, Android TV, web and mobile all play the channels through Jellyfin's Live TV.
- **Builds itself.** On install it looks at your library, turns on the 10 channels it can fill best and numbers them 101+.

## Install

1. In Jellyfin, open **Dashboard → Plugins → Repositories** (on older layouts, **Plugins → Catalog → ⚙**) and add:
   - **Name:** `Channel Free`
   - **URL:** `https://raw.githubusercontent.com/scooperman912-prog/ChannelFree/main/manifest.json`
2. Go to **Catalog**, find **Channel Free** under *Live TV*, and install it.
3. Restart Jellyfin. In Docker, if the dashboard sits on "Restarting", run `docker restart jellyfin`.

### Requirements

- **Jellyfin 10.11** or newer. No other plugins are needed.
- *Optional:* [Intro Skipper](https://github.com/intro-skipper/intro-skipper) lets Channel Free cut end credits short using the credit markers it detects. Without it, credits are only trimmed when a file has a chapter named "Credits".
- *Optional:* a GPU with VA-API (Intel/AMD) for hardware encoding. Without one, Channel Free encodes on the CPU.

## Set up (one click)

1. Open **Dashboard → Plugins → Channel Free**.
2. On the **Get started** card, click **📺 Connect to Live TV**. This adds Channel Free's tuner and TV guide to Jellyfin's Live TV for you.
3. Wait for the green **Guide up to date** light at the top of the page, then open **Live TV** in any Jellyfin app.

Your starter lineup is already picked: the 10 channels your library fills best, numbered 101+. Everything else is listed and ready to flip on. To have it pick again later, use **Setup & settings → ↻ Re-pick my lineup from the library**.

<details>
<summary>Connect failed, or you'd rather set it up by hand?</summary>

Channel Free tells Jellyfin to read the channels from `http://localhost:8096`. If Jellyfin uses a different port, sits behind a reverse proxy or can't reach itself there, change **Internal Jellyfin URL** under **Setup & settings**, save, and click **Connect to Live TV** again.

To set it up manually, **Setup & settings → Hook it up to Live TV** shows your two personal links:
1. **Dashboard → Live TV → Tuner Devices → +** → *M3U Tuner* → paste the **M3U** link → Save.
2. **Dashboard → Live TV → TV Guide Data Providers → +** → *XMLTV* → paste the **XMLTV** link → Save.

If the links ever change, for example after you move servers or restore a backup, the page shows **Fix Live TV links** to update them in one click.
</details>

## Using it

**Your package** is every channel you get. Click a channel to manage it:

- **Shuffle | In order.** Shuffle mixes episodes across seasons and keeps two-parters together. In order plays by release date and loops.
- **Even mix | Weighted mix.** Weighted lets you rank shows left to right so your favorites air more often. Tonight's Mix shows each show's share of airtime.
- **Episodes in a row.** Airs 2 or 3 episodes of a show back-to-back, like a sitcom block. You can also set it per show from the ⋯ menu.
- **+ Add to channel.** Add single titles or whole collections, or bring in every title from a genre, network/studio or keyword tag (new ones join automatically). **Keep out** blocks a genre, network or tag from that channel.
- **↻ Rebuild schedule.** Re-plans everything after what's on now. Wait for the green light before reloading the guide on your TVs.

**On the remote:** in the TV guide, press **Record** on what's on now to restart it, or on a later program to jump to it. Back out within the revert window and the channel returns to what was on before.

**While watching:**
- An info banner shows for 7 seconds when you tune in: title, episode, end time, a progress line and what's next ("Next episode" when the same show carries on, "Next" when another one follows). Your own logo (`CablePackage/banner-logo.png`, transparent) sits bottom right. Subtitles wait until the banner is gone.
- An optional "Up Next" card plays before a different show or film: its artwork with a slow zoom, the title, the episode or year, and your own logo (the same `banner-logo.png`).
- Optional station idents and commercials from your own clips play between programs (see below).
- A program with no audio in your preferred language gets that language's text subtitles drawn into the picture. Episodes with neither are skipped on shuffled channels.
- Your own watermark (`CablePackage/watermark.png`, transparent) fades into the corner for 15 seconds every 10 minutes. No file, no watermark.
- End credits are cut short when a credits marker exists (from Intro Skipper or a "Credits" chapter).

**Station idents and commercials (your own clips):**

Channel Free can play short video files of your own between programs, the way a real channel has idents and ad breaks. They are plain files in folders next to the plugin's settings (`config/plugins/configurations/CablePackage/`), not library items, so they never show up in the guide or in a channel's lineup.

| Folder | What plays |
|---|---|
| `idents/` | One clip, picked at random, before each new show or movie on every channel. |
| `idents/<channel key>/` | Idents for one channel. When this folder has clips, that channel uses it instead of the shared one. |
| `commercials/<channel key>/` | Commercials for one channel, played after the ident. A channel without this folder never gets any. |

- A channel's key is the last part of its guide id: `quasi-`**`key`** (see the M3U link under **Setup & settings**).
- Clips need a picture and a sound track. Any format ffmpeg reads works; they are re-encoded like everything else on the channel.
- The same ident (or the same commercials) never plays twice in a row when there's more than one to pick from.
- On a channel that is a single show, the clips play between its episodes (there is never a "new show" moment there).
- The order at the start of a program is: ident, commercials, "Up Next" bumper, program. The guide shows the program starting when the ident starts.
- Switches under **Setup & settings → Station idents & commercials**: idents on or off (on by default; nothing plays while the folders are empty), skip the "Up Next" bumper when an ident plays, commercials on or off (off by default) and how many per break, and whether to also play them between episodes of the same show.
- After adding or removing clips, click **↻ Rebuild all** to see the change right away. Otherwise the next few hours stay as planned and the clips show up after that.

**Film pre-rolls (your own clip before a movie):**

Separate from the channels: when someone plays a movie from the library, Channel Free can have Jellyfin play one of your clips first, like a cinema's "feature presentation" card. Off by default.

- Jellyfin only plays pre-rolls that are library items, so the clips need a library of their own: make a folder, put the clips in it, and add it as a library (type "Home videos and photos" works; turn its metadata downloaders off).
- Every viewer needs access to that library, or they get no pre-roll. To keep it off people's home screens, hide it per user (user settings → Home → uncheck it under "Display"), don't take the access away.
- There is no switch on the settings page yet. Set these in the plugin's configuration (Dashboard → API, `POST /Plugins/5490ddb4bf7148aba53c09045405062e/Configuration`): `FilmPrerolls` true, `FilmPrerollFolder` the folder as Jellyfin sees it, and optionally `FilmPrerollUsers`, a comma-separated list of user names to limit it to (empty = everyone; handy for trying it on yourself first).
- One clip is picked at random per movie, never the same one twice in a row. Episodes never get one, and neither do the channels.
- Seasonal clips: put them in a folder inside the pre-roll folder whose name starts with two dates, `MM-DD_MM-DD`, for example `12-01_12-26 Christmas`. From the first date to the second (both included, every year) only that folder's clips play; the rest of the year they never play. `12-27_01-02` runs over New Year. The dates follow the time zone in the plugin's settings.
- It works on clients that ask the server for intros ("cinema mode"): the web client and the official TV apps do; some third-party apps don't, and viewers can switch cinema mode off in their own playback settings.

**Messages of your own (an API, no page yet):**

A message ("Happy New Year", "Going dark at 10 tonight") takes the place of a station ident from one moment to another. The schedule and the guide don't change, so it is on the air at the next break.

- Put one or more clips without words in `CablePackage/looks/`, one MP4 each (H.264 with AAC sound, 1280x720). The name without `.mp4` is the look's key: lowercase letters, digits and dashes.
- Every call needs an administrator or an API key:

| Call | Does |
|---|---|
| `GET /QuasiTV/admin/messages` | the looks, and every message: on or not, how often and when it was last shown |
| `GET /QuasiTV/admin/messages/channels` | the channels that are on, with their breaks a day |
| `POST /QuasiTV/admin/messages/{id}/clip` | `{"look": "...", "picture": "<base64>"}`: lays a transparent 1280x720 PNG with your words over the look |
| `GET /QuasiTV/admin/messages/{id}/clip` | the clip that came out |
| `PUT /QuasiTV/admin/messages/{id}` | `{"name", "startUtc", "endUtc", "channels", "every", "beforeFilms"}`; leave `channels` out for all of them, `every: 2` is every other break |
| `DELETE /QuasiTV/admin/messages/{id}` | takes it off and deletes its clip |

- You choose the `id`: 8 to 40 lowercase letters and digits.
- A message only replaces an ident of its own length (within a second), so make the looks as long as your idents. Without idents there is nothing to replace. If a message's clip is missing or broken, the ident plays.
- Several messages at once take turns.
- With `beforeFilms`, the message plays before movies instead of the usual pre-roll while it is on. That needs film pre-rolls (above) switched on; its clip goes in a `Messages` folder inside the pre-roll folder, which never plays as an everyday pre-roll.

**Tags you can add in Jellyfin's metadata editor:**
- `cable:<channel key>` adds a title to a channel.
- `cable:exclude` keeps a title off every channel.
- `cable:keep-credits` plays a title's credits in full.

### Built-in channels

| Channel | Picks from your library |
|---|---|
| After Hours | Grown-up animated shows (TV-14/TV-MA) |
| Saturday Morning | Kids' animated shows |
| Action Pack | Action, thriller, crime and war movies (1985+) |
| Classic Cinema | Movies made before 1985 |
| Tearjerkers | Romance and TV movies |
| Prestige TV | Acclaimed and HBO-studio shows plus acclaimed movies |
| Fright Night | Horror, plus Halloween episodes in October |
| Kids Classics | Family and animated movies with kids' ratings |

### Time Machine

One more built-in channel, off until you turn it on in the channel editor: **Time Machine** plays every show in your library, but only the episodes first aired in a five-year window. The window moves forward one year at the start of each month and the years are part of the channel's name in the guide ("Time Machine 1990–1994", then "Time Machine 1991–1995" the month after). When the window reaches the current year it starts over.

- Long-running shows come up more often than short ones, but not in proportion (a show's share grows with the square root of its episodes in the window), so one big show doesn't take the channel over.
- Episodes without a first-aired date are never played on this channel.
- The month changes by the server's clock; the next six hours of the guide are kept, the rest is re-planned for the new years.
- Three settings in the plugin's XML (`TimeMachineFirstYear`, default 1990; `TimeMachineYears`, default 5; `TimeMachineStartMonth`, filled in with the month you first run it, e.g. `2026-12`) set where it starts and how wide the window is.

There's also one **genre channel** for every genre with 15+ movies and one **network channel** for every network with 4+ shows. You can create your own channels too. Everything can be renamed and renumbered.

## Playback and hardware

Channels are encoded on the fly to H.264, 720p by default, using **VA-API** (Intel/AMD, `/dev/dri/renderD128`) when it's available. If it isn't, Channel Free falls back to software encoding (x264). To use VA-API in Docker, pass `/dev/dri` through to the Jellyfin container. Bitrate, banner, credits, bumpers and audio language settings are all under **Setup & settings**.

## Build from source

```bash
git clone https://github.com/scooperman912-prog/ChannelFree
cd ChannelFree
JELLYFIN_PLUGINS=/path/to/jellyfin/config/plugins JELLYFIN_CONTAINER=jellyfin bash scripts/build-and-install.sh
```

The script builds inside the official .NET 9 SDK Docker image, so you don't need .NET installed. The timekeeping of a live stream has its own tests: `dotnet run` in `tests/`. Releases are automatic: bump the version in `meta.json` and the `.csproj`, push to `main`, and GitHub Actions builds the zip, creates the release and adds it to `manifest.json`.

## License

GPLv3. See [LICENSE](LICENSE). Bundled DejaVu and Gelasio fonts are under their own licenses (`Fonts/LICENSE_DEJAVU`, `Fonts/LICENSE_GELASIO`). The bumper stinger is original, generated by `Sounds/make-stinger.py`.

Channel Free is a community plugin and isn't affiliated with Jellyfin. Network and studio names only appear when they come from your own library's metadata.
