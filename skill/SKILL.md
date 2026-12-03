---
name: screen-capture
description: Take, annotate, redact and verify screenshots with Bennyhoff Screen Capture (ScreenRender). Use whenever the task involves capturing a window or region, marking up a screenshot with arrows/boxes/callouts, hiding passwords or connection strings in an image, reading text off a screen, checking what state an app window is in, or building training steps, a Word doc or an email from screenshots.
---

# Bennyhoff Screen Capture

A headless CLI (`sr`) plus a tray app (`srui`) at `{SR}`.
`sr` is what you drive; `srui` is the user's interactive tray/editor — never launch it to do
your own work, it opens a window and blocks.

```
$sr = '{SR}\ScreenRender.ps1'
& $sr <command> ...
```

Full reference: `{SR}\README.md`. Read it before doing anything
unusual; this file is the working loop and the traps.

## The loop that works

1. **Capture** — `sr capture -Window "Fabric*" -Out shot.png -Quiet`
2. **Perceive** — `sr ocr shot.png` to read it, or open the PNG with Read to look at it
3. **Author** — write a `-Spec` JSON of annotations
4. **Apply** — `sr annotate shot.png -Spec spec.json -Out marked.png -Quiet`
5. **Verify** — Read `marked.png` and check the callouts landed where you meant

Step 5 is not optional. Authoring and checking are separate passes.

## Traps that have actually bitten

**Images are downscaled before you see them.** A 2964px capture arrives at 2000px — the
harness states the factor. Coordinates read off the displayed image are in *displayed*
space. Multiply, or you will be out by ~1.5x. Measured: an eyeballed estimate scaled
correctly came within 1px of truth; unscaled it was 700px wrong.

**Prefer OCR coordinates over your eyes for anything textual.** `sr ocr <file> -Find 'Commit'`
returns native-resolution boxes. Use your eyes for judgement (which button matters, what
looks sensitive) and OCR for numbers.

**OCR misreads short or stylised strings** — a button reading `OK` came back as `0K`.
Assert on distinctive multi-word phrases, not two-character labels.

**Repeating a flag needs array syntax**: `-Badge "1,820,410","2,640,300"`. Passing the
flag twice is a PowerShell binding error.

**`-Crop` takes an int array, not a string**: `-Crop 100,200,900,600`.

**Annotation coordinates are IMAGE coordinates, after any `-Crop`.**

## Commands

| | |
|---|---|
| `sr capture` | `-Window "pat"` / `-Monitor n` / `-Region x,y,w,h` / `-Full`, `-Delay ms`, `-NoActivate` |
| `sr ocr` | read text; `-Find <regex>` for boxes, `-Expect <regex>` to assert (exit 1 if absent), `-Json` |
| `sr annotate` | `-Spec f.json` or `-Arrow/-Box/-Highlight/-Badge/-Text/-Redact/-Crop` |
| `sr scan` | find likely secrets; `-Apply` redacts them solid |
| `sr resize` | set a window's visible frame size, e.g. before a series so every step matches |
| `sr scroll` | tall content: scroll and stitch. Prefer `-Region` (the viewport) over `-Window`; check the reported seam confidences. |
| `sr doc` | a capture series to .docx (real heading styles + TOC; `-NoToc`) |
| `sr deck` | a capture series to .pptx (16:9, title slide + one slide per step) |
| `sr script` | a narration script (JSON) for a series |
| `sr video` | narrated slideshow MP4 from a series (`-Delay ms` sets the silent slide length) |
| `sr renumber` | close numbering gaps in a series (`-Apply`) |
| `sr windows` | list window titles to target |
| `sr profiles` | `default`, `email` (1200px + shadow), `training` (numbered series + `steps.md`) |

Always pass `-Quiet` when scripting: it prints only the saved path.

## Checking app state before you act

`sr ocr` works on a live window with no file:

```powershell
& $sr ocr -Window "SSMS*" -NoActivate -Expect 'Restore Database'
if ($LASTEXITCODE -ne 0) { throw "the dialog is not open" }
```

`sr capture` takes `-WaitFor <regex>` directly: it polls with OCR and only then captures,
and throws (writing nothing) on timeout. Use this instead of guessing with `-Delay` — a
refresh that usually takes four seconds can take eleven on a busy machine.

Before a series, `sr resize "Fabric*" -Size 1280,800` makes every step the same dimensions.
It raises the window as well: a capture of a rectangle photographs whatever is in FRONT of
it, so sizing without raising gets you a picture of the wrong app at exactly the right size.

Both of these read what is on screen, so the target must be visible.

## Annotation spec

```json
[ { "type": "redact",    "rect": [328,251,152,23], "mode": "solid" },
  { "type": "box",       "rect": [220,130,450,180] },
  { "type": "arrow",     "from": [745,255], "to": [792,106] },
  { "type": "badge",     "n": 1, "at": [745,268] },
  { "type": "highlight", "rect": [300,58,240,22] },
  { "type": "text",      "at": [240,340], "text": "Credentials are redacted" } ]
```

Malformed entries produce a message naming the field, not a null reference.

## Redaction — the one thing that can cause harm

`solid` is the ONLY mode safe for passwords, tokens, connection strings or customer names.
`pixelate` and `blur` are cosmetic and partially recoverable. The pixels are replaced in the saved file, but with
`-Out` the original input stays on disk: share only the redacted file.

`sr scan` **suggests, it does not certify.** OCR only sees text it can resolve, so an empty
result is not proof an image is safe to publish. Say so when reporting.

## Building deliverables

**Training series** — every capture into one numbered folder with a `steps.md`:
```powershell
& $sr capture -Window "Fabric*" -Profile training -Series "Fabric Lakehouse Setup" `
    -Slug open-workspace -Caption "Open the workspace list" -Quiet
& $sr doc "Fabric Lakehouse Setup"     # -> .docx with each step and its screenshot
```

**Narrated video** — `sr script "Series"` writes a narration script seeded from the captions.
Turn each line into `<image name>.wav` or `.mp3` with a text-to-speech tool, in the series folder,
then run `sr video "Series"` (needs ffmpeg). It checks that no slide is blank; it cannot judge
pacing or voice, so ask the user to watch it.

**Email** — every save puts the finished image on the clipboard, so the user can paste it into a
message with Ctrl+V.

## What you cannot do

You cannot see the live screen and cannot click or type into a desktop app. Target captures
by **window title**, **monitor** or **explicit region**. Drag-to-select is the user's, via the
tray.

## Privacy

Reading a capture puts its contents into your context, and a screen often shows private data.
Capture the specific window you need, never the full desktop unless the user asked for it, and
report file paths rather than repeating what the image shows.
