# MICE.Web

The browser front end: Blazor WebAssembly running the NES core (`NESMachine`) in the page.

- `Emulator.cs`: the .NET side, called from JavaScript once per animation frame (`RunFrames`); hands the picture and
  sound back through `[JSImport]` memory views. Battery saves go to `localStorage`.
- `wwwroot/js/mice.js`: timing (NES frames per real time, nudged by the sound queue), keyboard and gamepads, the
  canvas (fill or integer scaling, fullscreen) and the audio context.
- `wwwroot/js/mice-audio-worklet.js`: plays the samples from a ring buffer.

## Build and run

The emulator needs ahead-of-time compilation to run at full speed (interpreted it is far too slow), and that only
happens on publish. It needs the `wasm-tools` workload for .NET 11 (`dotnet workload install wasm-tools`).

```powershell
dotnet publish MICE.Web -c Release -o publish/web
```

Then serve `publish/web/wwwroot` from any static web server (`.wasm` must be served as `application/wasm`) and open it.
`dotnet run --project MICE.Web` also works for UI changes, but runs the emulator interpreted, well below full speed.

Keys: arrows, X = A, Z = B, Enter = Start, Tab = Select. Standard-mapping gamepads work too.
