<div align="center">
  <img src="Resources/Icons/pulse%20logo.png" alt="Pulse Logo" width="128" height="128" />
  <h1>Pulse Monitor</h1>
  <p><b>A lightweight, precise, and beautiful hardware monitoring overlay for Windows.</b></p>
  <p>
    <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-blue?style=flat-square" alt="Windows 10/11" />
    <img src="https://img.shields.io/github/license/refora-technologies/pulse-monitor?style=flat-square" alt="License" />
    <img src="https://img.shields.io/github/v/release/refora-technologies/pulse-monitor?style=flat-square" alt="Release" />
    <img src="https://img.shields.io/github/downloads/refora-technologies/pulse-monitor/total?style=flat-square" alt="Downloads" />
  </p>
  <p>
    <a href="https://pulse.reforatech.com">🌐 Website</a> &nbsp;·&nbsp;
    <a href="https://github.com/refora-technologies/pulse-monitor/releases/latest">⬇️ Download</a> &nbsp;·&nbsp;
    <a href="https://pulse.reforatech.com/privacy.html">🔒 Privacy</a>
  </p>
</div>

<br/>

## Overview

**Pulse** by Refora Technologies is a highly optimized hardware monitoring overlay designed to deliver real-time telemetry of your system's critical components. Built from the ground up for minimal performance impact, Pulse gives power users, gamers, and developers granular insight into CPU, GPU, Memory, and frame rate vitals—all through a premium, customizable user interface.

## Screenshots

<div align="center">
  <img src="Resources/Screenshots/control-panel.png" alt="Control Panel" width="260" />
  <img src="Resources/Screenshots/overlay-tiles.png" alt="The overlay in tiles" width="200" />
  <img src="Resources/Screenshots/overlay-list.png" alt="The overlay as a list" width="150" />
  <br/><br/>
  <img src="Resources/Screenshots/sensors-cpu.png" alt="The Sensors window" width="400" />
  <img src="Resources/Screenshots/network.png" alt="The Network page" width="400" />
</div>

## Key Features

- **Real-Time Telemetry:** Instant readouts for CPU/GPU Temperatures, Clock Speeds, Usage, Power Draw, VRAM/RAM utilization, FPS, Network throughput (upload/download), data used today, Disk Activity, and battery charge.
- **FPS Monitoring:** Tracks the frame rate of whatever app or game currently has focus, powered by a bundled PresentMon capture — works with any GPU vendor. An optional **1% Low** tile reports the frame rate at the 99th percentile of recent frame times, measured over the last 2,000 frames or 30 seconds, whichever is shorter. That shows stutter an average frame rate hides.
- **In-Game Overlay:** Turn it on and Pulse draws your readings inside the game itself, so they stay on screen in full-screen games too. Out of the box it is a slim line at the top centre of the screen, set flush with its edge; give it its own position, size, opacity and readings if you like. It only draws your readings, works in 64-bit DirectX 11 and 12 games, and never goes into games with anti-cheat, where your normal overlay stays instead. If you like, it can also show in heavy apps such as benchmarks and emulators, or in most apps. Off until you turn it on.
- **Keyboard Shortcuts:** Show or hide the overlay, open the control panel, or switch compact mode from anywhere, including inside a game. Off until you turn them on, and Pulse refuses combinations that other software needs.
- **Sensors Window:** Everything your PC reports in a window of its own, starting with an overview of every part. Each part shows its main reading in a large graph, then every sensor it has, with the lowest, the highest and the last minute. Put any of Pulse's readings on the overlay from there, including five advanced ones: busiest core, a bar for each core, GPU hot spot, GPU memory clock and GPU voltage.
- **Network Use:** See which apps use your connection, how much, and which websites and countries the data goes to, now or over weeks and months. Set a data limit for the whole PC or one app, and let Pulse keep an app offline until the limit starts again. It is all counted and kept on your PC, and one switch turns it off.
- **GPU Selection:** On laptops and multi-GPU systems, choose exactly which adapter the GPU tiles read from, or leave it on automatic. Automatic shows your built-in graphics while the graphics card sleeps, and goes back to the card when it wakes.
- **Dynamic Overlay:** Three looks to choose from: tiles with bars, a compact list, or every reading on one straight line along the edge of the screen. Right-click the overlay in free-drag mode for quick access to the control panel.
- **Ultra-Fast Polling:** Choose how often readings are taken, from every 5 seconds down to twice a second.
- **Arrange It Your Way:** Drag tiles into any order you like, or move them with the keyboard, and place the overlay by dragging it, snapping it to a corner, or sliding it into position.
- **Resilient Sensor Reading:** Sensors are read in an isolated background process, so a graphics driver fault cannot take Pulse down with it. Pulse also notices when a GPU is switched off or comes back, re-detects your hardware on its own, and keeps trying to open sensors that were not ready rather than giving up for the rest of the session.
- **One-Click Updates:** Click Update Now and Pulse downloads the update, installs it and opens again by itself, with nothing to answer. It checks the update's SHA-256 checksum first and refuses one that doesn't match, and downloads to a location only administrators can write to.
- **Your Language:** English, Spanish, Russian, German, French, Brazilian Portuguese and Simplified Chinese. Pulse follows Windows, or pick one in the control panel. [Help translate it](docs/TRANSLATING.md) into yours.
- **Easy on Laptop Batteries:** On laptops with a separate graphics card, Pulse leaves the card alone while it sleeps instead of waking it to read it. Its tiles say "asleep" until something uses the card again.
- **Optional Sensor Driver:** CPU temperature, CPU power and CPU clock need the PawnIO sensor driver, which setup offers and ticks by default. It is unticked for you if FACEIT's anti-cheat is installed, because FACEIT will not start while it is present. Without it, those tiles explain what they need and can install it later from Pulse.
- **Diagnostics:** One click writes a report to your desktop, leading with what went wrong and how often, and listing the sensors on your PC and which one each tile uses. Small enough to attach to a bug report, and nothing is sent anywhere.
- **Refora Design Language:** A calm dark theme in neutral greys with one violet accent, powered by the Plus Jakarta Sans font family for crisp, elegant readability.
- **Zero Configuration Setup:** Self-contained, so it runs without installing a separate .NET runtime.

## Technical Stack

- **Framework:** .NET 10.0 (WPF)
- **Architecture:** MVVM, with sensors read in a separate helper process
- **Hardware Integration:** LibreHardwareMonitor
- **Frame Rate Capture:** PresentMon
- **In-Game Overlay:** C++ with Dear ImGui, drawn through DirectX 11 and 12
- **Data Serialization:** Newtonsoft.Json

## Installation

**Requirements:** 64-bit Windows 10 or 11 on an x64 processor. The optional sensor driver is x64 only, so setup will refuse an ARM64 machine rather than install something that cannot work.

Download the latest installer from the [website](https://pulse.reforatech.com) or the [releases page](https://github.com/refora-technologies/pulse-monitor/releases/latest). Nothing else needs to be installed first.

1. Run `PulseSetup.exe`.
2. Follow the on-screen instructions.
3. Pulse launches when setup finishes and opens its control panel. It stays in the system tray after that.

> **Note on Administrator Privileges:** Pulse runs as administrator, because reading hardware sensors and capturing frame rates both need it. To report a security problem, see [SECURITY.md](SECURITY.md).

## Configuration & Usage

Once launched, right-click the Pulse icon in the Windows system tray and choose **Open Control Panel**, or double-click the icon. From the control panel, you can:
- Toggle the visibility of specific hardware tiles (e.g., *CPU Temp*, *GPU Power*, *FPS*), or open **All sensors** to see every reading in the Sensors window and add the advanced ones.
- Reorder tiles by dragging the handle on each one, or with **Alt + arrow keys**. The overlay follows the order you set here.
- Choose which GPU the GPU tiles read from on multi-GPU systems.
- Show RAM and VRAM as used / total instead of just used.
- Define overlay opacity, background and size, and its position from 0 to 100 % across the screen, including which display to use on multi-monitor setups.
- Fade the overlay's background independently of its text, down to just the readings floating on screen, and reset opacity, background and size to the default look in one click.
- Resize the overlay with the **Size** slider, or by dragging the corner at its bottom right in Free Drag mode.
- Place the overlay precisely with the **X and Y** sliders, or drag it where you want it.
- Choose the **Overlay look**: tiles with bars, a compact list of values, or every value on one straight line. In a corner or against an edge of the screen, the overlay joins the edge, and a dragged overlay moves onto a nearby edge as you bring it close.
- Adjust the hardware polling rate (0.5s, 1s, 2s, 5s).
- Show network speeds in megabytes per second or megabits per second.
- Show the battery charge level on a laptop, the same figure Windows shows, with a small sign for charging, plugged in or on battery.
- Turn on **advanced readings** such as each CPU core, and drag them into place like any other.
- Choose the language Pulse is shown in.
- Set keyboard shortcuts for the overlay, the control panel and compact mode.
- Turn on the **in-game overlay**, see which game it is showing in, turn it off for a single game, choose where it shows, and give it its own position, look and readings.
- Un-dock the overlay to manually drag it to any custom position on your desktop — right-click it in this mode for quick access to the control panel or to hide the overlay.
- Save a diagnostics file from the **About** section if you need to report a problem.

## Contributing and Support

- **Found a bug?** [Report it](https://github.com/refora-technologies/pulse-monitor/issues/new/choose), with a diagnostics file if you can.
- **A question or an idea?** Ask in [Q&A](https://github.com/refora-technologies/pulse-monitor/discussions/categories/q-a) or share it in [Ideas](https://github.com/refora-technologies/pulse-monitor/discussions/categories/ideas).
- **A security problem?** Report it privately, as [SECURITY.md](SECURITY.md) explains.
- **Want to build Pulse or send a change?** [CONTRIBUTING.md](CONTRIBUTING.md) covers building, the tests, and how changes are made. Every push is built and tested on GitHub, and releases are built there too, from pinned tools, with the third-party programs Pulse ships checked against their official releases.

## License

This project is licensed under the **GNU General Public License v3.0 (GPLv3)**.

You are free to use, modify, and distribute this software, provided that any derivative works are also open-source and licensed under the identical terms. See the `LICENSE` file for the complete terms and conditions.

Pulse bundles and links to the following open-source components: LibreHardwareMonitor (MPL-2.0), the PawnIO sensor driver (GPL-2.0-or-later), PresentMon (MIT), Dear ImGui (MIT), Newtonsoft.Json (MIT), flag-icons (MIT) and DB-IP's IP to Country Lite (CC BY 4.0). See `THIRD-PARTY-NOTICES.txt` for full attribution.

---

<div align="center">
  <p>Crafted by <b>Refora Technologies</b></p>
  <p><a href="https://reforatech.com">reforatech.com</a></p>
</div>
