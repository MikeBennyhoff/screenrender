# ScreenRender

**What it does:** Windows screen capture with arrows, numbered callouts and redaction.  
**Who it is for:** Anyone who writes emails, tickets or training steps with screenshots.  
**Install:** download the zip from the [Releases page](https://github.com/MikeBennyhoff/screenrender/releases/latest) and unzip it. Needs PowerShell 7.  
**More:** [Free tools](https://bps-corp.com/Free/Tools). SQL Server audits, monitoring and AI tools: [Bennyhoff Products and Services](https://bps-corp.com).

**Bennyhoff Screen Capture** for Windows.

Screen capture with arrows, numbered callouts and real redaction — built for
producing email screenshots and training steps. Two front ends over one engine:

- **Interactive** (`srui`) — tray app, global hotkeys, dimmed drag-to-select overlay,
  annotation editor with undo.
- **Headless CLI** (`sr`) — scriptable and agent-driveable; no window ever appears.

Both render and save through the same C# `Renderer`/`Exporter`, so what the editor
previews is produced by the code that writes the file.

Requires [PowerShell 7](https://aka.ms/powershell) on Windows 10 or later. No NuGet and no
Python — GDI+ and WinForms from the runtime that is already there. `sr video` also needs
[ffmpeg](https://ffmpeg.org) on your PATH. The C# compiles once and is then cached as a
DLL, so start-up is about 0.3s rather than 1.9s.

```
ScreenRender\
  ScreenRenderUI.ps1   interactive entry point (tray / one-shot / edit a file)
  srui.cmd             launcher for it
  ScreenRender.ps1     headless CLI
  sr.cmd               launcher for it
  config.json          defaults + output profiles
  lib\SrNative.cs      Win32: DPI, window bounds, global hotkeys
  lib\SrRender.cs      the engine: annotation model, renderer, exporter, capture
  lib\SrUi.cs          overlay, editor, tray
  lib\SrCore.psm1      PowerShell surface: config, capture, argument shaping
  lib\SrBuild.ps1      compiles the C# (and caches the built assembly)
```

---

# Interactive

```bash
srui
```

Download or clone this folder anywhere. If Windows blocks the downloaded files, run
`Get-ChildItem -Recurse | Unblock-File` in it once. Double-click `srui.cmd`, or run `srui` from a terminal if the
folder is on PATH. With no arguments it launches detached and hidden — no console window
is left behind. With arguments (`srui -Region`) it runs in the current console so you can
see the saved path.

**The tray icon** is a green arrow on a small white rounded square. On Windows 11 new tray
icons start hidden in the overflow — click the `^` chevron to find it, and drag it onto
the taskbar (or Settings → Personalization → Taskbar → Other system tray icons) to keep it
visible.

- **double-click** the icon — capture a region
- **right-click** — capture region / window under cursor / full screen, edit an existing
  image, open the output folder, exit

A balloon confirms it started and lists the hotkeys; another confirms each save with the
path.

**Start it with Windows:**

```bash
srui -InstallStartup
```

Drops `Bennyhoff Screen Capture.lnk` in your Startup folder and generates `ScreenRender.ico` (16/32/48/
256px, drawn by the same code as the tray icon) for it. Remove it with
`srui -UninstallStartup`, which is safe to run when it is not installed.

The shortcut points straight at `pwsh` with the hidden, STA arguments rather than going via
`srui.cmd`, so nothing flashes at login. It deliberately uses the version-stable
`…\WindowsApps\pwsh.exe` alias: the running-process path of a Store PowerShell install is
version-stamped (`…Microsoft.PowerShell_7.6.4.0_x64…`) and would break at the next update.

### Hotkeys

Configured as **preference lists** — the first key not already owned by another app wins:

```json
"HotkeyRegion": "PrintScreen, F9",
"HotkeyWindow": "Shift+PrintScreen, Shift+F9",
"HotkeyFull":   "Ctrl+PrintScreen, Ctrl+F9",
"HotkeyRepeat": "Alt+PrintScreen, Alt+F9"
```

PrintScreen is what everyone reaches for and is usually already taken — Greenshot, ShareX
and Snagit all grab it — so each line names a fallback. The tray menu relabels itself with
whatever actually bound, so it never advertises a key that failed, and the startup balloon
lists both. Retire the other tool and PrintScreen is claimed on next start with no config
change. `F10`/`F11` are deliberately not defaults: apps use them for menus and fullscreen.

### The tray menu

- **Profile ▸** — switch between `default`, `email` and `training` live. This used to mean
  exiting and relaunching with `-Profile`.
- **Series…** — set or clear the series name, so a training run goes into its numbered
  folder without a restart.
- **Repeat last region** — re-shoot the last rectangle with fresh pixels. A tutorial is the
  same panel ten times; re-dragging it by hand makes every step a slightly different size.
- Edit an existing image, open the output folder, exit.

**The overlay.** The desktop is captured *before* the overlay appears, so the screen
freezes and the overlay never photographs itself. Then:

- **drag** for a free region
- **click a window** to snap to its exact frame (hover highlights it)
- a **magnifier** follows the cursor with a crosshair and the live pixel coordinate, so a
  border can be hit exactly — one pixel of slop shows up as a grey line down the edge of
  every screenshot. It samples the undimmed desktop, so colours read true.
- **Esc** or **right-click** to cancel

**Timed capture ▸** in the tray waits 3, 5 or 10 seconds before the overlay appears. Menus
close the moment the overlay takes focus, so without a head start they cannot be shot.

**The editor** opens on every capture.

**Copy is the first button on the toolbar**, labelled and in the accent green. It is the most-used
action in the editor — grab, mark up, paste into Outlook — so it sits under your hand
rather than buried on the right with the save controls.

The rest of the toolbar is grouped **tools · style · redaction · edit · view**, with Name,
Save and Save As pushed right and Save as the primary. The colour button is a
swatch showing the colour in use; the thickness picker sets it for new annotations. The
redaction-mode control **only appears while you are redacting**, and says `solid — safe` in
green or `blur — cosmetic` in bold amber, because that is the one control here that can
hurt you.

**Single-click a tool to use it once** (it falls back to Select); **double-click to keep it
active** — what you want when placing five badges in a row.

**Right-click an annotation** for Delete, Duplicate, Bring to front, Send to back and
Colour. Z-order is list order: last drawn sits on top.

Colour, thickness and redaction mode are remembered between sessions in `state.json` —
last-used values, kept out of `config.json` so that file stays yours to curate.

| Tool | Key | |
|---|---|---|
| Select | `V` | move and resize; drag the handles, `Del` to remove |
| Arrow | `A` | drag from the tail to the arrowhead |
| Box | `B` | outline |
| Mark | `H` | translucent highlighter |
| Badge | `N` | numbered step circle, auto-increments |
| Text | `T` | click, type the caption |
| Redact | `R` | hide pixels — see the warning below |
| Crop | `C` | drag; annotations move with the crop |

`Ctrl+Z` undo (including undoing a crop) · `Ctrl+C` copy · `Ctrl+S` save ·
`Ctrl+wheel` zoom · `Esc` deselect, then close.

**Naming a capture.** The toolbar has a **Name** box. Type something like
`SSMS - Restore DB` and on save you get:

```
Pictures\ScreenRender\20260808-142233_ssms-restore-db.png
```

with `"caption": "SSMS - Restore DB"` in the sidecar, and that text as the heading in
`steps.md` when you are in a series. It starts prefilled with the auto-slug
(`window`, `region`) so there is always something sensible there.

While the Name box has focus the single-letter tool shortcuts are suppressed, so typing
"SSMS - Restore DB" enters a name rather than firing the Select, Redact and Text tools.
`Ctrl+S` still saves from anywhere.

The name also feeds the **caption band** below, if the profile has one turned on. For
free-placed text anywhere **on** the screenshot, use the Text tool (`T`).

Other entry points:

```bash
srui -Region -ProfileName email
```
```bash
srui -Edit "C:\Shots\workspace-list.png"
```

`-Edit` also reads the `.srx.json` sidecar. The marks are already part of the saved picture, so
they are drawn again on top of it; with a caption band, border or resize they can land offset.
Add `-NoEditor` to capture straight to disk.

---

# Headless CLI

```
sr capture   [source] [annotations] [output]
sr scroll    -Region x,y,w,h | -Window pat    scroll and stitch into one tall image
sr annotate  <file.png> [annotations] [output]
sr edit      [file.png]              opens the interactive editor
sr ocr       <file.png>|-Window pat   read the text; -Find <re> boxes, -Expect <re> asserts
sr scan      <file.png> [-Apply]     find likely secrets, optionally redact them
sr doc       <series>                export a training series to .docx
sr deck      <series>                export a training series to .pptx
sr script    <series>                write a narration script (JSON) for a series
sr video     <series>                narrated slideshow MP4 from a series
sr resize    <title pat> -Size w,h [-Position x,y]   size a window's VISIBLE frame
sr skill     [-Apply]                 check / install the agent skill
sr windows   [title pattern]
sr profiles
```

## Scrolling capture

For content taller than the screen — a long page, a long list, a query result grid:

```bash
sr scroll -Region 827,801,1237,1101 -Out long.png
sr scroll -Window "Chrome*" -MaxShots 20 -Notches 4
```

It scrolls, captures repeatedly, works out how much of each new capture the previous one
already showed, and joins them with no duplicated or dropped rows. It prints the overlap
and match confidence for every seam, and warns loudly if any seam had no detectable
overlap — that is the failure that quietly loses content.

**Prefer `-Region` over `-Window`.** Give it the scrolling viewport itself and the job is
unambiguous. With `-Window` it has to work out which rows are title bar, ribbon and status
bar by watching what holds still, and that detection is best-effort: chrome that animates
can defeat it. A window capture that reports 0% matches is almost always chrome in the
frame — re-run against the viewport region.

Two ways to scroll. It tries posting a wheel message straight at the window, which touches
nothing else on the desktop; many modern apps ignore posted input, so it checks whether the
view actually moved and falls back to parking the pointer over the target and turning the
wheel. `-ScrollBy Message|Pointer` forces one. Nothing clicks or types — it turns a wheel
over a region you named.

Matching is exact-first, then tolerant. Exact is unambiguous when consecutive captures
really are the same pixels shifted. Real apps re-render text at the new position — glyph
grid-fitting depends on where a glyph lands, so byte-identical rows never recur — and the
fallback compares a coarse per-row luminance signature instead. Tolerant matching is second
because it can be fooled by very repetitive content.

## Sizing a window before a series

```bash
sr resize "Fabric*" -Size 1280,800 -Position 200,120
```

Sets the **visible** frame to exactly that. `GetWindowRect` includes an invisible resize
border the DWM frame bounds exclude, so asking naively for 1280 yields a window that
photographs at about 1264 — every step in a series subtly the wrong size. This compensates,
and a capture afterwards comes out at exactly 1280x800.

It raises the window too. Sizing one you cannot see is pointless: a capture of that
rectangle photographs whatever is in *front* of it, and you get a picture of some other app
at exactly the right dimensions. `-NoRaise` opts out.

## Waiting for the screen to be ready

```bash
sr capture -Window "Fabric*" -WaitFor "Refresh complete" -WaitTimeout 60000
```

Polls the target with OCR until the text appears, then captures. This replaces guessing
with `-Delay`: a refresh that usually takes four seconds takes eleven when the capacity is
busy, and a fixed delay either wastes time or photographs a spinner. On timeout it throws
and captures nothing, rather than saving the wrong moment.

It reads what is actually on screen, so the target must be visible — an occluded window
gives you the text of whatever is covering it.

## Reading a screen

```bash
sr ocr shot.png
sr ocr shot.png -Find "Commit"          # native-resolution boxes for that word
sr ocr -Window "SSMS*" -Expect "Restore Database"   # exit 1 if it is not on screen
```

Works on a file or straight off a live window/region with no file involved, which makes it
a state check: assert the dialog is open before capturing, instead of guessing with
`-Delay`. `-Json` emits words with boxes.

Caveat: OCR misreads short or stylised strings — a button reading `OK` came back as `0K`.
Assert on distinctive phrases, not two-character labels.

## Finding secrets

```bash
sr scan "C:\Shots\portal.png"
```

OCRs the image and flags likely secrets — values after a `Password:`/`Token:`/`Key:` label,
plus self-identifying ones (`sk-…`, `ghp_…`, JWTs, `AKIA…`, `Pwd=` connection strings,
emails, GUIDs). Prints each with its confidence and box, and a ready-made `-Spec`.
Add `-Apply` to redact them solid in one step.

OCR uses `Windows.Media.Ocr`, which ships with Windows — nothing to install. It runs in a
**Windows PowerShell 5.1** side process (`lib\SrOcr.ps1`) because pwsh 7 cannot resolve the
WinRT types.

The list shows only the first two characters of what it found.

**This suggests; it does not certify.** OCR only sees text it can resolve, so an empty
result is not proof a screenshot is safe to publish.

## Narrated slideshow video

```bash
sr script "Fabric Lakehouse Setup"     # narration.json, seeded from the step captions
# edit the text, then make the audio files with any text-to-speech tool, in the same folder
sr video  "Fabric Lakehouse Setup"     # -> .mp4
```

A slideshow rather than a screen recording, deliberately: the stills are already
annotated, already redacted and already scanned, so nothing leaks; fixing step 7 means
recapturing one image instead of reshooting twelve minutes; and the narration comes from an
editable script, so a fluffed line is a re-render, not a retake.

Slides crossfade into each other (`-Fade 0.7` seconds by default, `-Fade 0` for hard cuts).
The fade is clamped to well under the shortest slide so it always lands in the quiet tail
after the narration rather than dissolving over someone mid-sentence — and each audio
segment is shortened to match, because every crossfade pulls the following slides earlier
and the error would otherwise accumulate down the video.

Each slide is held for the length of its narration clip plus 0.8s. Clips are matched by
filename — `01_open-workspace.mp3` beside `01_open-workspace.png` — in the series folder or
a `narration/` subfolder, in .wav/.mp3/.m4a. **No narration is fine**: slides get a fixed
duration (`-Delay 6000` for 6s each) and the video is silent. Nothing here needs a GPU or a
model server; narration arrives as files.

Output is 1920x1080, images fitted and padded rather than stretched, H.264 + AAC.

**It verifies itself.** After building, it seeks to the midpoint of every slide, extracts
the frame and measures luminance, and reports a table. This exists because `gdigrab` will
happily produce a perfectly valid MP4 that is entirely black — correct duration, correct
resolution, correct frame count, no pixels. Metadata checks pass on a black video; only
looking catches it.

What it cannot check is pacing, whether the voice sounds right, or whether the thing is
watchable. Watch it before you send it.

## Exporting a series to PowerPoint

```bash
sr deck "Fabric Lakehouse Setup"
```

A 16:9 deck: a title slide, then one slide per step with the caption as the heading and the
screenshot fitted below it — scaled to fit and centred, never stretched. `-NoTitleSlide`
drops the opener. Written as OOXML directly, so PowerPoint is not required to produce it.

## Exporting a series to Word

```bash
sr doc "Fabric Lakehouse Setup"
```

Writes a `.docx` beside the images: a title, a table of contents, then each step as a
heading (`Step 3 - caption`, taken from the sidecar) with the screenshot inlined and scaled
to the page. Accepts a series name or a folder path. Written directly as OOXML — no Word,
no library.

Headings use **real Word styles** with outline levels, not bold-and-large text, so they
appear in the Navigation pane and a TOC field can find them. The TOC is populated on open
(`updateFields` in `settings.xml`) rather than sitting there as a placeholder; `-NoToc`
omits it.

### Sources

| Flag | Meaning |
|---|---|
| *(none)* / `-Full` | the whole virtual desktop, all monitors |
| `-Monitor 2` | one monitor, 1-based |
| `-Window "Fabric*"` | match by title; activates, restores if minimized, crops to the real painted frame |
| `-Region 100,200,900,600` | explicit `x,y,w,h` in virtual-screen coordinates |
| `-Delay 2000` | wait before grabbing (time to open a menu) |
| `-NoActivate` | with `-Window`, don't bring it forward — captures it as-is, occluders and all |

`sr windows` lists what `-Window` can match. Minimized windows show `min` and no
coordinates; capture restores them first.

### Annotations

Coordinates are **image** coordinates — relative to the captured image's top-left,
**after** `-Crop`.

| Flag | Format |
|---|---|
| `-Arrow` | `"x1,y1,x2,y2[,#hex]"` — **from** x1,y1 **to** the arrowhead at x2,y2. Green (`#15803D`) by default, matching the app mark. |
| `-Box` | `"x,y,w,h[,#hex]"` |
| `-Highlight` | `"x,y,w,h[,#hex]"` — yellow marker; adapts itself over a dark UI, see below |
| `-Badge` | `"n,x,y"` |
| `-Text` | `"x,y,the caption text"` — commas after the second belong to the text |
| `-Redact` | `"x,y,w,h[,solid\|pixelate\|blur[,block]]"` |
| `-Crop` | `x,y,w,h` (a plain int list, not a string) — applied first |
| `-Spec` | path to a JSON array of annotation objects |

**Repeating a flag needs array syntax, not a repeated switch:**

```powershell
# right
# in PowerShell (through sr.cmd, put several items in a -Spec file instead)
.\ScreenRender.ps1 capture -Monitor 1 -Badge "1,820,410","2,640,300"
# wrong - PowerShell rejects a parameter given twice
sr capture -Monitor 1 -Badge "1,820,410" -Badge "2,640,300"
```

Redactions are always applied before anything is drawn, so an arrow authored earlier is
never swallowed by a blur authored later.

### Output

| Flag | Meaning |
|---|---|
| `-Out path.png` | explicit path. `annotate` with no `-Out` edits **in place** |
| `-Slug name` | filename slug; default is derived from the source |
| `-Profile email` | apply a profile from `config.json` |
| `-Series "Lesson Name"` | series mode (see below) |
| `-Caption "..."` | caption for the sidecar and `steps.md` |
| `-MaxWidth 1200` | downscale override (`0` = no limit) |
| `-Clip` | also copy to the clipboard |
| `-Quiet` | print only the saved path — use this when scripting |

Default naming: `Pictures\ScreenRender\20260808-142233_workspace-list.png`. In `config.json`,
`{Pictures}` means your Pictures folder, and `%NAME%` variables work too.

---

## Profiles

Defined in `config.json`, and shared by both front ends:

| Profile | Behaviour |
|---|---|
| `default` | full resolution, straight to `OutputDir` |
| `email` | downscale to 1200px, soft drop shadow, rounded corners |
| `training` | full resolution into `Pictures\ScreenRender\Training\<series>\`, appends to `steps.md`. No caption band — `sr doc` and `sr deck` supply the heading, and a band would say it twice. |

## The clipboard

**Every save also puts the image on the Windows clipboard**, so you can paste straight into
Word, Outlook, PowerPoint or Teams without going near the file. It is published as
`CF_BITMAP` / `CF_DIB` / `CF_DIBV5`, and it survives the CLI process exiting — a
`sr capture -Clip` from a script is still pasteable afterwards.

What lands on the clipboard is **the same image that was saved** — annotations, downscale,
caption band and shadow included, not the raw grab. `Ctrl+C` in the editor produces that
same image too, without saving.

Turn it off per profile with `"Clipboard": false` in `config.json` if you would rather the
tool left your clipboard alone.

## The caption band

A titled strip drawn onto the image at save time, so the screenshot still says what it is
once it has been pasted into an email or a doc:

```
┌────────────────────────────────────┐
│ Step 3 - SSMS - Restore DB         │  <- the band
├────────────────────────────────────┤
│                                    │
│           the screenshot           │
└────────────────────────────────────┘
```

It **grows the canvas** rather than overlaying, so it never hides a pixel of the capture.
The text is whatever the caption is — the editor's **Name** box, or `-Caption` from the
CLI — prefixed with `Step N - ` on a numbered series shot.

Off by default. The `training` profile turns it on; enable it elsewhere per profile in
`config.json`, or per invocation with `-Band top` / `-Band bottom` / `-Band none`.

| Setting | |
|---|---|
| `BandPosition` | `none` (default), `top`, `bottom`. A typo throws rather than being ignored. |
| `BandBackground` / `BandColor` | strip and text colours |
| `BandTextSize` / `BandBold` | 18px bold by default |
| `BandPadding` | breathing room, and therefore the strip's height |
| `BandAlign` | `left` (default) or `center` |
| `BandShowStep` | prefix `Step N - ` in a series |

With no caption there is nothing to say, so no band is added and the image is untouched.
Long captions wrap onto more lines and the strip grows to fit.

Order at save is **downscale → band → shadow**: the band's text keeps its configured size
instead of shrinking with a downscaled screenshot, and the shadow wraps image and caption
as one object.

**The editor previews it live.** The band is drawn as part of the canvas — above or below
the screenshot, exactly where it will be in the file — and it re-wraps as you type in the
Name box. The strip is the real one from the renderer, drawn at the width the export will
use and then scaled to the zoom, so if a downscale makes a long caption wrap onto a second
line you see that in the editor.

Annotation coordinates are unaffected: a top band shifts where the image is *drawn* in the
canvas, and nothing else. Drawing at a spot still lands on the pixel under the cursor.

The shadow and the downscale are still not previewed; those change the frame around the
image rather than the image itself. Final dimensions are reported on save.

## Series mode — the training workflow

```powershell
sr capture -Window "Fabric*" -Profile training -Series "Fabric Lakehouse Setup" `
   -Slug open-workspace -Caption "Open the workspace list"
```

Or interactively, which is usually what you want for a lesson:

```bash
srui -ProfileName training -Series "Fabric Lakehouse Setup"
```

The editor's Name box becomes the step caption. Either way you get:

```
Pictures\ScreenRender\Training\fabric-lakehouse-setup\
  01_open-workspace.png
  02_new-item.png
  steps.md          <- numbered headings + image refs, ready to write into
```

```bash
sr renumber "Fabric Lakehouse Setup" -Apply
```

Closes the gaps after you delete a step: renames the PNGs and their sidecars to a
contiguous `01..N` and rewrites `steps.md` to match, carrying each caption with its image.
Previews by default — `steps.md` is prose you hand-edit, so rewriting it is destructive in
a way renaming files is not.

Step numbers come from the **highest existing `NN_` prefix in the folder, plus one** — not
from the file count — so deleting a shot mid-series leaves a gap rather than reusing a
number and overwriting a later step. Files without a numeric prefix are ignored, so you
can drop a `notes.png` in the folder: only `NN_` files are steps, so it is not numbered or exported.

One thing this does not do: deleting a PNG leaves its heading behind in `steps.md`,
pointing at a file that no longer exists. `steps.md` is append-only because it is a file
you hand-edit — reconciling it automatically would eat your captions. Delete the stale
heading yourself.

## The sidecar

Every save writes `<file>.png.srx.json` recording the source, profile, crop, caption and
the exact annotation list, which `srui -Edit` reads back.

Redactions are the exception — see below. They are recorded in the sidecar but the
original pixels are gone, so reopening lets you move the block without revealing what was
under it in the *saved* file. Moving a redaction in the editor before saving **does**
re-expose the pixels underneath, and the editor warns when you do it.

## The highlighter on dark backgrounds

A marker pen works by darkening light paper. Over a dark UI the same translucent wash just
turns the band olive — and turning the alpha up to bring the colour back **crushes** the
contrast of the light text underneath (luminance separation falls from 123 to 38 going from
alpha 0.35 to 0.8). More yellow is the wrong fix.

So the highlight measures the luminance under itself. Over a light backdrop it behaves
exactly as before. Over a dark one (mean luminance < 110) it uses a lighter wash and adds a
solid yellow edge: the region reads as marked by *colour*, without flooding the text.

Turn it off with `"HighlightAdaptive": false` for the old uniform behaviour.

## A note on the arrow outline

`ArrowOutline` draws a pale halo under the arrow. It is **off** by default: it existed to
rescue a dark red arrow on a dark UI, and the green arrow does not need it. Turn it back on
with `"ArrowOutline": true` if you shoot very dark terminals.

If you do, note the geometry: `AdjustableArrowCap` sizes are in **pen widths**, so the
outline pen (wider than the arrow) must have its cap divided back down, or the halo head
balloons into a white triangle around the tip. That maths is in `Renderer.Draw`.

## Redaction — read this before hiding a password

Redaction is **destructive**: the pixels are replaced before the PNG is written, so there
is no recoverable original inside the file. But the three modes are not equally safe. Check the saved image before you share it:

| Mode | Use for |
|---|---|
| `solid` (default) | **passwords, tokens, connection strings, customer names.** Fills with a flat colour — verifiably unrecoverable. |
| `pixelate` | cosmetic. Looks better in a deck; block size ≥ 16 only. Not for secrets. |
| `blur` | cosmetic only. Blurred text is often partially recoverable. **Never for secrets.** |

In the editor the mode starts at `solid` every time. A mistyped color or mode falls back to an opaque block, and the command line refuses a
redaction that would cover nothing.

What redaction does **not** cover:

- Redacting an existing image from the editor saves a **new** file; the original stays on
  disk. `sr annotate` and `sr scan -Apply` without `-Out` overwrite the original.
- A capture saved or copied before you redacted it still exists, including in Windows
  clipboard history.
- A window capture is named after the window title (file name and caption). Give your own
  `-Slug` or name if the title holds something private.
- A window that cannot be brought to the front is captured with whatever covers it.
- The sidecar (`.srx.json`) records the window title, the file path and your caption and
  text annotations. Do not send it along with the picture.
- `sr scan` redacts only what OCR read and recognized; for a value with spaces it may
  cover only the first word.

If you need the unredacted original, capture twice — the tool keeps no shadow copy.

## Agent-driven use

`-Quiet` prints only the path and `-Spec` takes the whole annotation set as JSON, so
Claude can capture a window, mark it up from a description, and hand the file to an
Outlook draft with no human in the loop:

```powershell
sr capture -Window "Fabric*" -Spec callouts.json -Profile email -Quiet
```

Claude cannot watch your screen live — it cannot drag-select, and it targets a capture by
**window title**, **monitor** or **explicit region**. But it *can read the PNG afterwards*,
so the annotation pass does not need coordinates from you:

1. `sr capture -Window "Fabric*" -Out shot.png -Quiet`
2. read `shot.png` — find the button, spot the connection string, see what needs cropping
3. write a `-Spec` from what it saw and run `sr annotate`
4. read the result and correct anything that landed badly

Step 4 is what makes it reliable: the annotated file can be checked the same way it was
authored. Redaction benefits most — Claude can find the password in the image rather than
being told where it is.

**Privacy:** reading a capture puts its contents into the model's context, and `sr ocr` prints
all the text it reads, secrets included.

## The agent skill

`skill\SKILL.md` is an instruction file for Claude Code. `sr skill -Apply` writes a copy to
`%USERPROFILE%\.claude\skills\screen-capture\`, with this folder's path filled in.

```bash
sr skill            # in sync / drifted / not installed
sr skill -Apply     # write or overwrite the installed copy
```

Run `sr skill` again after updating ScreenRender.

## Notes for maintainers

- **The built assembly is cached.** `Add-Type -TypeDefinition` runs Roslyn over ~85KB of
  C# on *every* invocation — about 1.9s, which was half the wall-clock cost of a
  screenshot. `Initialize-SrAssembly` now compiles to a DLL under
  `%LOCALAPPDATA%\ScreenRender\asmcache` and loads that instead: ~0.3s.

  The cache key is a SHA-256 of the exact source text being compiled, plus the reference
  list and the runtime version — so it cannot go stale. Edit any `.cs` file and the key
  changes and it recompiles; revert the edit and the original DLL is picked back up. Core
  and core+UI are cached separately. Compilation goes to a temp name and is then moved
  into place, because two `sr` commands can start at once and a half-written DLL at the
  real path would poison every later run. If the cache directory is unwritable the tool
  still works, just at the old speed. `SCREENRENDER_NO_ASM_CACHE=1` forces a fresh
  in-memory compile.
- The C# is compiled into the session by `lib\SrBuild.ps1`. The reference list there is
  fussy on purpose: passing `-ReferencedAssemblies` *replaces* the defaults, and
  `System.Drawing.Common`, `System.Private.Windows.GdiPlus` and
  `System.Windows.Forms.Primitives` only resolve by full path. Those paths are found by
  probing the framework directory on disk, **not** by scanning loaded assemblies — whether
  a given one is loaded yet depends on what the host touched first, which made the build
  succeed or fail at random between identical runs.
- Core and UI compile in **one** pass, so whether the UI is included is decided at import
  time: `Import-Module lib\SrCore.psm1 -ArgumentList $true`. Asking for the UI after the
  core is already loaded throws a clear error rather than a duplicate-type one.
- WinForms needs STA. `ScreenRenderUI.ps1` detects an MTA host and relaunches itself with
  `pwsh -sta`, so it works however it is invoked.
- `DrawToBitmap` does not drive `UserPaint` controls, so the editor canvas comes out blank
  under it. To test the canvas, invoke `OnPaint` directly with your own `Graphics`.

## License

[MIT](LICENSE). It comes as it is, with no warranty. Redaction and secret scanning are aids; you
are responsible for what you share.
