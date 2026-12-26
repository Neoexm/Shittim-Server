# Shittim Server

A private server for Blue Archive's Steam release, written in C# on ASP.NET Core (.NET 10). Progress lives in a local SQLite database, and it's far enough along that the game is just playable: log in, pull, clear stages, decorate the cafe.

Questions, bugs, support, or anything else: https://discord.gg/GANwPn9xX6

## Features

- Play without touching the official servers
- Pull on gacha banners with the real rates or custom rates, or set up whatever banner you want from the Control Center
- Replay the koyuki incident
- See hidden game notices
- Replay any old event and minigame
- Clear campaign stages: normal, hard, extra, sweeps, and strategy maps with a working enemy phase
- Decorate the cafe, save and load presets, and get rotating visitors to invite
- Claim daily/weekly missions, achievements and attendance rewards
- Craft, open item boxes and select tickets, and spend in the shops (AP, eligma, secret stones)
- Read the story at your own pace, or unlock all of it with one button
- Give yourself any student, item or currency through the admin panel, and send yourself mail
- Run as many accounts as you like from one install


## Installation

Grab Shittim Control Center from the [releases page](https://github.com/Neoexm/Shittim-Server/releases). It handles the whole setup: downloads the server, installs the .NET 10 SDK and mitmproxy if they're missing, and trusts the proxy's CA certificate. When the readiness card says everything is ok, press the start server button, wait for the server to start then launch Blue Archive from Steam.

The Control Center acts as the admin panel. accounts, inventory, mail, gacha, events, and all other features can be found there. The console also keeps itself, aswell as the server fully up to date

## Status

Actively maintained. 37 of the 38 issues opened so far are closed (December 2026).

## Contributing

Pull requests are welcome.

1. Install the .NET 10 SDK, then fork the repo and branch off `main`.
2. Keep each PR to one fix or feature.
3. Run the tests on Windows: `dotnet test Shittim-Server.Tests --filter "ExternalExcel!=true"`
4. In the PR, say what was broken, how you fixed it and how you tested it. Mention the client version if you tested in game.

For bugs, open an issue with your server log and client version, or ask on Discord. Contributions are released under the same licence as the project.

## Credits

Maintained by [Neoexm](https://github.com/Neoexm). Thanks to everyone whose code is in here:

- [semine](https://github.com/Flambae): the original C# server import, shops, crafting and gacha
- [Shirayuki39](https://github.com/Shirayuki39): MomoTalk fixes
- [niyaniya-lab](https://github.com/niyaniya-lab): full account import
- [reisamagico](https://github.com/reisamagico): student list

Also includes code from [BlueArchiveAPI](https://github.com/cc004/BlueArchiveAPI) by cc004 (AGPL-3.0) and an xxHash implementation by differentrain (MIT).

## Licence

[AGPL-3.0](LICENSE). If you run a modified version for other people, you have to share your source too. This covers the server code only. Blue Archive, its assets and its data belong to their owners.

## Disclaimer

For educational and research purposes only. Not affiliated with Nexon.
