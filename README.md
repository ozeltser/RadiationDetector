# Radiation Monitor

Run `publish\RadiationDetector.exe` on Windows x64. Keep the other files in the publish folder alongside it. Open one copy at a time. The default connection is COM7 at 2400 bps, 8N1.

## Connect and monitor

- Choose **Connection settings** to select or type a COM port and choose a baud rate. **Save and connect** remembers both settings on this PC and starts a new session. The detector's own baud rate must already match.
- The app reads the model, calibration, history layout and clock when connecting. Startup can take several seconds at 2400 bps. The app compares both clocks in whole seconds and asks only when the detector is more than one second ahead or behind the PC. **Set clock** rechecks the difference, writes the PC's local time only if still needed, and verifies the result. **Keep device time** or dismissing the dialog leaves it unchanged. Live logging continues while the prompt is open.
- The dashboard polls CPM and CPS once a second. Change the trend unit or the 1, 5 or 15 minute window. Average and peak refer to live CPM samples for the session. Disconnecting resets the chart and releases the port. The log persists.
- **Retrying** means the app is trying to reconnect. Check the USB cable, power, serial settings and any other applications using the port. A failed history transfer can cause a reconnect in counts-only mode. Use **Disconnect** and **Connect** to retry the full sync.

## Dose estimate

Hover over the dose reading to see the calibration points read from the detector. Reconnect after changing calibration. The app calculates an estimated µSv/h from the current CPM by interpolating from zero through the three points and extending the final slope above the highest point. The observed points were 60 CPM at 0.39 µSv/h, 240 at 1.56 and 1000 at 6.50. These correspond to 0.0065 µSv/h per CPM. The app reads them again on connection. An invalid calibration leaves the estimate blank. This display provides no safety assessment.

## Log and history

The local log for this detector is `%LOCALAPPDATA%\RadiationDetector\readings.sqlite3`. **Export CSV** writes a dated snapshot alongside it and opens the folder. The log is shared across port changes and intended for one detector. It grows until archived or removed. Connection preferences are stored in `connection.json` in the same directory.

Click the free-space reading to switch between KiB and percent free. Both show the same estimate taken at connection time. The app probes the detector's 64 KiB history ring for unused space. A full ring overwrites its oldest data.

History downloads in small blocks between live polls. Keep the detector connected until the restored count appears. On completion the app imports timestamped records into unoccupied UTC seconds. A live reading takes precedence. Repeated imports are deduplicated by device timestamp and memory address. The app estimates historical UTC times using the detector clock offset measured before any approved clock adjustment. Previously unrecorded clock changes, overwritten data, missing timestamps and unsupported record types can leave gaps or uncertain times. The app does not change the detector's recording mode.

| CSV column | Meaning |
| --- | --- |
| timestamp_utc | UTC second used to match log entries |
| source | live or history |
| interval_s | Original sampling interval in seconds |
| cpm, cps | Detector counts. Second history supplies CPS, minute or hour history supplies a CPM value |
| usv_h | Estimated dose rate for live samples with valid calibration |
| device_local_time | Original detector timestamp for history, before offset correction |

The live chart and statistics cover the current session. Use the CSV for older data. Empty fields mean that the measurement is unavailable.

## Development

Open `RadiationDetector.slnx` in Visual Studio with WinUI and .NET 10 support and select x64. Close the published app before starting a debugging session. The app runs unpackaged.

Run the offline protocol checks and publish from the project root in PowerShell.

```powershell
dotnet run --project .\tests\ProtocolTests.csproj
dotnet publish .\RadiationDetector\RadiationDetector.csproj -c Release -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:PublishTrimmed=false -p:PublishReadyToRun=false --self-contained true -r win-x64 -o .\publish --nologo
```

The implementation targets the tested GMC-300E Plus reporting `GMC-300Re 4.62`. Other GMC-300 firmware revisions only enable count polling. This firmware uses a 256-byte GETCFG reply, mixed-endian calibration pairs and one extra trailing byte in SPIR replies. The program sends SETDATETIME only after a positive answer to the connection prompt. The offline tests use a simulated wire and an in-memory database.

Reference material includes the [GQ manual](https://www.gqelectronicsllc.com/gmc_300e_plus_user_guide.pdf), [GQ protocol downloads](https://www.gqelectronicsllc.com/comersus/store/download.asp), [history record markers](https://gqelectronicsllc.com/forum/post.asp?FORUM_ID=14&REPLY_ID=3196&TOPIC_ID=4948&method=ReplyQuote), [GeigerLog configuration layout](https://github.com/ckuethe/geigerlog/blob/master/gdev_gmc.py) and [PyGMC interpolation](https://pygmc.readthedocs.io/en/latest/_modules/pygmc/devices/device_rfc1201.html).
