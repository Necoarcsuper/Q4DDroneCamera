# Changelog

## 1.0.0
- Initial public release by `necoarc1`.
- 100% GPU URP RenderGraph pipeline (`RenderPassEvent 490`) for pixelation (`8%–100%`), drone FPS cap (`0–60 FPS`), and freeze-on-signal-loss — keeping grass, terrain details, drone airframe, Physical HMD, HUD, and minimap completely intact.
- 100% GPU URP Post-Processing color grading (`ColorAdjustments`) + 2D-strip LUT (`ColorLookup`) for posterization (`ColorLevels` 2–256) and color inversion (`BHOT`).
- 360° continuous horizontal and `±88°` vertical gimbal camera rotation on Q-4D with seamless `LerpAngle` interpolation.
- Dynamic datalink signal quality with `DatalinkNetwork` (friendly airbases, AWACS/radars, unit relays, terrain line-of-sight, EW jamming) and `LaunchPoint` modes, plus `FreezeOnSignalLoss` (`NO SIGNAL // DATALINK LOST`).
- Procedural EO optics overlays (scanlines, sensor grain, glitch bars, vignette, corner brackets, blinking `● REC`, telemetry) and synthesized gimbal servo + end-stop audio.
- Minimalist in-game settings menu (`F7`, configurable via `MenuToggleKey`) with keyboard value input on all sliders, 6 presets (`Custom` default), per-effect toggles, auto-saved config, and `EN / RU` language switcher.
