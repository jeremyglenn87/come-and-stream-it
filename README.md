<img src="flag.png" width="320" alt="A white flag with a black radio, a lone star and the words Come and Stream It">

# Come and Stream It

Free, no-nonsense internet radio for Windows. No ads, no accounts, no tracking. One small program.

## What it does
- Plays AM/FM and internet stations from around the world
- Pause, rewind, jump back to live, and record
- Shows the current song and album art when the station sends it
- Docks to the edge of your screen and hides until you need it
- Built-in radio map (small window or full screen) with music, news, sports and faith stations, NOAA weather radio, public scanner streams and tunable receivers
- **Near me** and **Browse** tabs, so you can pick something without searching
- Gear button: start with Windows, desktop icon, Start menu entry

## Run it
1. Download the zip from **Releases** and extract all of it.
2. Double-click `ComeAndStreamIt.exe`. Keep the other files beside it.

Windows may warn that the app is unrecognized because it isn't signed. Choose **More info**, then **Run anyway**.

## Build it
Double-click `build.bat`. It uses the C# compiler that comes with Windows, so there is nothing to install.

## Where things are kept
- Settings and favorites: `%APPDATA%\ComeAndStreamIt`
- Recordings: `Music\Come and Stream It`

Recordings are for your own personal use.

## Credits
- Station directories: [Radio Browser](https://www.radio-browser.info/) and TuneIn's public listings
- Station locations: FCC data, via [radio-station-db](https://github.com/osiriusspirit/radio-station-db) (MIT)
- Places: [GeoNames](https://www.geonames.org/) (CC BY 4.0), via geonamescache (MIT)
- Airports: airportsdata (MIT). Counties: us-atlas (ISC)
- Map: [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors
- Weather radio streams: volunteers listed at [WeatherUSA](https://www.weatherusa.net/radio)
- Receivers: the [KiwiSDR](http://kiwisdr.com/public/) network

This is an independent hobby project. It is not made by, endorsed by or connected with any of the services above.
Don't rely on it for emergency or weather warnings.
