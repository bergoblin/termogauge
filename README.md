# TermoGauge

Temperatures, fans and lights of a Windows 11 desktop PC in one small app. It shows your PC as a drawing, keeps the fans on a safe curve and sets every light at once or one by one.

![Monitor](docs/monitor.png)

| Lighting | Fans | Power |
| --- | --- | --- |
| ![Lighting](docs/lighting.png) | ![Fans](docs/fans.png) | ![Power](docs/power.png) |

By Bergoblin. Free, without ads, accounts or telemetry. In English, Spanish and Brazilian Portuguese.

## Install

1. Download `TermoGauge_Setup.exe` from [Releases](https://github.com/bergoblin/termogauge/releases).
2. Run it. The app is not signed, so Windows may warn you: choose "More info" and "Run anyway". The release shows the SHA-256 of the file, to check it with `Get-FileHash`.
3. A five-step tour explains the rest.

The installer copies the app to Program Files and can start it with Windows. If the [PawnIO](https://github.com/namazso/PawnIO.Setup) driver is missing, it downloads it from its author and checks its signature. The driver is what lets the app read the sensors. The app also needs the Microsoft Edge WebView2 Runtime, which Windows 11 has. Uninstall it from Windows Settings; PawnIO stays, because other apps may use it.

## What it works with

It was made for one PC and tested only on it. The rest is based on what the libraries support, so **expect gaps, and please report them**.

| Part | Tested | Others |
| --- | --- | --- |
| Temperatures and fans | Gigabyte B550M DS3H AC R2, Ryzen 5 5500, Radeon RX 9060, two NVMe drives | What [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) reads |
| Fan control | The same board | Only fans that pass the test of the app |
| Board lights | IT5702 controller | No others yet |
| RAM lights | ENE `DIMM_LED-0103` (Trident Z RGB) on an AMD board | `DIMM_LED-0102`; nothing else is touched |
| Keyboard | Royal Kludge RK S98, by cable | No others yet |

Things to know on another PC:

- The drawing is a Cooler Master Elite 301, to scale. Settings lets you choose the CPU cooler and how many front fans you have, but not another case yet.
- The app warns about a CPU from 80 °C and runs the fans at full speed from 85 °C. Some processors are designed to work at 95 °C, and on those it will be louder and more alarmed than needed.
- Two drives fit in the drawing; the list shows all of them.
- It is for desktop PCs, not for laptops.

## Safety

- **The BIOS keeps the fans** until the fan test passes and you choose a profile. It gets them back if a fan fails, the temperature is lost, the PC sleeps or the app closes. If the app crashes, a second process sets the fans to full speed; restart Windows afterwards.
- **Nothing is saved on the board or the RAM.** RAM lights are used only after you allow it, and two separate checks refuse any address outside those of the lights, so the chip that holds the data of the RAM cannot be written.
- **The keyboard stores every change**, so its color follows the temperature in four steps, at most every three minutes and 40 times a day.
- **It runs as administrator**, because the sensors need it. It writes only to its own folders, loads libraries only from its own folder and Windows, and the app opens no network connection.
- It stands aside while OpenRGB is open, because two apps must not control the same lights.

This program comes without any warranty. Controlling fans and lights is at your own risk.

## Details

- **Profiles.** Silent, Gaming and Night change fans and lights together. Default leaves the fans to the BIOS.
- **Color by temperature.** That of the hotter of CPU and GPU: blue at 40 °C, green at 60, amber at 75, red at 85.
- **Dust watch.** It learns for at least five days of games or heavy work how hot the PC gets, and tells when it runs 6 °C or more hotter with the same work.
- **Power.** Only the CPU and the graphics card measure theirs. The rest, marked with ≈, are typical values; a plug meter tells the exact total.
- **Lights and the PC.** They go off when it shuts down or sleeps. RAM shows its factory effect from power-on until you sign in.
- **People.** Settings belong to each Windows user. A copy of them can be saved to a file and loaded after reinstalling Windows.
- **Files.** Settings, reports and the error log are in `%LOCALAPPDATA%\TermoGauge`. For a problem, attach `sensor-report.txt`, `lights-report.txt` and `slot-report.txt` to an issue. Look at them first: they list your hardware.

## Build

The code is C# for .NET Framework 4.7.2, with an interface in plain HTML, CSS and JavaScript. It is built on Linux:

```bash
# Needs mono-devel, python3, zip, imagemagick and google-chrome.
# LIBS is a copy of the lib folder of the installed app.
LIBS=/path/to/lib bash build.sh
LIBS=/path/to/lib bash tests/run.sh  # the desktop side, with simulated hardware and attacks
python3 tests/ui.py               # the interface, needs playwright
python3 tests/tidy.py             # anything left unused
```

`src` is the app, `ui` its interface, `setup` the installer and uninstaller, and `tests` the tests. Translations are in `ui/i18n.js` and `src/Texts.cs`.

## License and thanks

[GPL-3.0](LICENSE). The libraries it uses keep their own licenses, listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Thanks to LibreHardwareMonitor and PawnIO, without which it could not read a single sensor.

Written by Bergoblin with the help of Claude.
