# Q-4D Drone Camera Realism

**Author:** `necoarc1`  
**Version:** `1.0.0`  
**Game:** Nuclear Option (0.35+, Windows & Native Linux)  
**Loader:** BepInEx 5

> **AI Disclosure:** The C# codebase, procedural audio synthesis, procedural UI/overlay textures, and documentation for this mod were created with AI assistance under the direction, design, and testing of `necoarc1`.

Adds realistic remote-operated drone camera immersion to the vanilla **Q-4D Hammerhead (`UCAV1`)** using **100% GPU-accelerated URP RenderGraph & Post-Processing** — keeping grass, terrain details, Physical HMD, cockpit airframe, HUD, and minimap completely intact and razor-sharp.

## Features

- **100% GPU URP RenderGraph Pipeline:** Injects directly into the real `Camera.main` at `RenderPassEvent 490` (after grass, trees, clouds, and transparents; before Physical HMD at `500`, cockpit airframe, and HUD/minimap). Zero secondary cameras, zero CPU `ReadPixels`.
- **GPU Resolution Scale / Pixelation (8%–100%):** Real downsampling with crisp `Point` or smooth `Bilinear` filtering.
- **GPU Drone FPS Cap (0–60 FPS):** Caps only the drone's 3D video feed while Physical HMD, HUD, and minimap stay at full native FPS.
- **100% GPU Color Grading & Posterization (LUT):** Native URP `ColorAdjustments` (saturation, contrast, brightness/exposure, RGB color tint) + 2D-strip `ColorLookup` LUT (color depth reduction / posterization `2–256` levels and `BHOT` color inversion).
- **360° Continuous Gimbal Camera:** Removes the vanilla `±165°` yaw clamp on Q-4D with seamless `LerpAngle` rotation across 180° and expands vertical pitch to `±88°`.
- **Dynamic Datalink Signal & Freeze-on-Loss:**
  - **`DatalinkNetwork` mode:** Live signal from your faction's airbases, AWACS/radars, and friendly aircraft/unit relays, affected by terrain line-of-sight and enemy EW jamming.
  - **`LaunchPoint` mode:** Distance from takeoff origin + low-altitude clutter + G-load interference.
  - **`FreezeOnSignalLoss`:** When datalink drops to `0%`, freezes the camera feed on the last frame (`NO SIGNAL // DATALINK LOST`) until the drone crashes or you press Eject.
- **EO Optics Overlay & Telemetry:** Individually toggleable scanlines, digital sensor grain, glitch bars, lens vignette, corner viewfinder brackets, blinking `● REC`, and live `AZ / EL / SIG` telemetry.
- **Procedural Gimbal Servo Audio:** Synthesized electric gimbal servo motor sound reacting to camera rotation speed + subtle mechanical end-stop tick at `±88°`.
- **Minimalist In-Game Menu (`F7`) with `EN / RU`:** Draggable dark tactical settings window (`MenuToggleKey` configurable via BepInEx Configuration Manager `F1`), keyboard numeric input for every slider, 6 one-click presets, `Custom` default, auto-saved config, and instant `EN / RU` language toggle.

## Installation

1. Install **BepInEx 5** for Nuclear Option.
2. Extract `Q4DDroneCamera-v1.0.0.zip` into your Nuclear Option game folder so that:
   ```
   Nuclear Option/
     BepInEx/
       plugins/
         Q4DDroneCamera/
           Q4DDroneCamera.dll
           meta.json
   ```
3. Launch the game, spawn in a **Q-4D Hammerhead**, and press **`F7`** to open the settings menu (press **`EN` / `RU`** in the top-right to switch language).

---

## Описание (RU)

Мод добавляет реалистичную камеру дистанционно управляемого дрона для ванильного **Q-4D Hammerhead** — полностью на видеокарте (**100% GPU URP RenderGraph + Post-Processing LUT**):
- **Трава, детали мира, корпус дрона, Physical HMD, миникарта и HUD** остаются полностью на месте и не пропадают ни при пикселизации, ни при цветокоре.
- **Пикселизация (`8%–100%`)**, **ограничение FPS камеры (`0–60 FPS`)**, **GPU-цветокоррекция** (насыщенность, контраст, яркость, RGB-оттенок, инверсия, уменьшение диапазона цветов).
- **Обзор 360°** без рывка на 180° и наклон **±88°** + процедурный **звук сервопривода камеры**.
- **Динамический даталинк** от дружественных авиабаз, ДРЛО/радаров и союзников с учётом рельефа и РЭБ + **заморозка кадра при потере сигнала (0%)** до падения дрона или катапультации.
- **Минималистичное меню настроек по `F7`** (переназначается в `F1`) с переключением языка **`EN / RU`**, пресетами и отдельным включением каждого эффекта.
