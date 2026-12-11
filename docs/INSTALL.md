# Install Yomifold Server

A pull request that changes the server release inputs produces a timestamped GitHub development prerelease after it merges into `main` and package smoke tests pass. Tags such as `v0.1.0-snapshot.20261203142000.94` encode the merge time in UTC and the PR number. A pushed stable version tag such as `v0.1.0` publishes a full release. Release notes include the merged PR, its description when available, the commit, installation guidance and GitHub's change summary. Windows and Linux packages are self-contained. The Windows setup program is unsigned. Verify manually downloaded assets against `SHA256SUMS.txt`. [GitHub Releases](https://github.com/desapoint/yomifold-server/releases)

## Database upgrades

The server applies pending SQLite migrations in order at startup and records them in `schema_migration`. Stop the server and back up its data directory before a maintenance upgrade. Run `MangaOrganizer.Server.exe --migrate` on Windows or `./MangaOrganizer.Server --migrate` on Linux to apply migrations without starting the server. Set `MANGA_ORGANIZER_DATA_DIR` to the same directory the server normally uses. A Docker container can run the same `--migrate` argument with its existing configuration volume mounted.

Migration SQL is embedded in the server and is available in the repository. Before merge, the Linux regression suite verifies fresh databases, legacy upgrades and repeated migration runs. Pull requests that touch Windows, scanning or packaging also run focused Windows checks. Release smoke tests start each package and check its WebUI and database. [Migration scripts](../src/MangaOrganizer.Server/Migrations) · [Verification workflow](../.github/workflows/release.yml)

When an existing database has pending migrations, startup and `--migrate` verify a copy of the SQLite database and server keys in `upgrade-backups` before applying changes. If backup verification fails, the upgrade stops. Keep the separate maintenance backup for media and recovery files. [Backup and restore rehearsal](UPGRADE-RECOVERY.md#packaged-startup-guard)

| Server | Release assets |
| --- | --- |
| Windows x64 | `MangaOrganizer-Setup-win-x64.exe` or `MangaOrganizer-win-x64.zip` |
| Linux x64 or ARM64 | `MangaOrganizer-linux-x64.tar.gz` or `MangaOrganizer-linux-arm64.tar.gz` |
| Docker amd64 or ARM64 | `MangaOrganizer-docker-install.zip` and a release image in GitHub Container Registry. Offline archives are `MangaOrganizer-docker-amd64.tar.gz` and `MangaOrganizer-docker-arm64.tar.gz`. |
| Unraid amd64 | `MangaOrganizer-unraid.xml` and the same Docker image |

Android, Windows and Linux clients use the server's WebUI. Use the Windows private-network option for devices on the same LAN, or a tunnel for deployments that bind to loopback. Keep the server's database and session keys in private local appdata.

## Windows x64

Run the setup program to install for your Windows user. Open **Yomifold Server** from the Start menu or run `MangaOrganizer.exe` from the portable ZIP. It starts the server in the background and opens the WebUI, including the one-time setup page on first launch. Open **Yomifold Server** again to see the server status and choose **Open WebUI** or **Stop server**. After stopping it, choose **Start server** to run it again.

Choose **Open server log** in the running server dialog to open the background server’s `server.log` in Notepad. The log is in the server data folder. Run `MangaOrganizer.Server.exe` directly when you need a terminal or want to pass server startup options.

Choose and confirm an owner password of 12–256 characters. Use **Browse server** to choose an optional library folder, then finish setup and sign in. The server shows setup until an owner has been configured. On later launches it opens directly in server mode. The default data folder is `%LOCALAPPDATA%\MangaOrganizer`.

The installer defaults to `http://127.0.0.1:8787`. Choose **Private local network** and a TCP port during setup to connect from another device on the same subnet at `http://<server-LAN-IP>:<port>`. Windows asks for administrator approval to create a firewall rule scoped to that executable, port, private network profile and local subnet. Finish the first-run owner setup on the server itself. Later, use **Modify** under Windows Installed Apps or **Modify Yomifold Server** in Start to change the port or network access. The installer keeps the library database and media. Portable installs can still configure the listener through `--urls` or `ASPNETCORE_URLS`.

In **Tools → Maintenance → Software updates**, select **Stable releases** or **Include prereleases**, then use **Check for updates** and **Review update**. The dialog shows the release changelog before you choose **Install and restart**. You can start the update from any browser signed in as the owner. Once the package is verified, the server shuts down gracefully and applies the update under its existing account. Installed Windows copies run Setup silently and reuse their registered port and firewall rule. Windows and Linux portable copies apply the verified archive. The running account needs write access to the installation directory.

Release changelogs list **New features**, **Changes**, and **Fixes**, with details from the pull requests and commits included in the release. The WebUI also loads the full changelog when GitHub publishes it as a separate attachment.

The updater keeps a copy of the previous binaries and restarts the server with its existing launch arguments. Startup backs up the database and runs pending migrations. Keep Settings open to see when the new version is ready. An installed copy running an older build that opens an interactive Setup wizard needs that wizard once to gain unattended updates. [GitHub Releases](https://github.com/desapoint/yomifold-server/releases)

## Linux x64 or ARM64

Extract the archive for your architecture (`uname -m` reports `x86_64` or `aarch64`). Use a supported glibc-based Linux distribution with the standard .NET native prerequisites. The server includes the .NET runtime.

```bash
mkdir -p "$HOME/manga-organizer"
tar -xzf MangaOrganizer-linux-x64.tar.gz -C "$HOME/manga-organizer"
cd "$HOME/manga-organizer"
./MangaOrganizer.Server
```

Use the ARM64 archive filename in `tar` on ARM64. Open the one-time setup link printed in the terminal, then choose your owner password and optional library folder. The default data folder is `MangaOrganizer` under your user's local application data directory. For unattended or non-loopback first startup, set `MANGA_ORGANIZER_BOOTSTRAP_PASSWORD` in the launching environment, then clear it after the owner has been configured.

## Docker Compose

1. Extract `MangaOrganizer-docker-install.zip` and copy `.env.example` to `.env` in that directory. Set the absolute `MANGA_ORGANIZER_MEDIA_PATH` to an existing host folder and enter the first-run password. Keep `.env` private.
2. Run `docker compose up -d` and open `http://127.0.0.1:8787`. The default image reference is pinned to the release digest. If registry access is restricted, use the offline option below.
3. After the first successful sign-in, clear the password value in `.env` and run `docker compose up -d --force-recreate`. Keep the `manga-organizer-config` volume for subsequent updates. The media folder is mounted read-only.

To install offline, run `docker load -i MangaOrganizer-docker-amd64.tar.gz` or use the ARM64 archive. Replace the image line in `.env` with the commented offline image reference from `.env.example` and use `docker compose up -d --pull never`. Include `--pull never` whenever recreating the offline container. If the GHCR package is private, authenticate to `ghcr.io` with a package-reading account or use the offline archive. The package owner can enable anonymous pulls by making the package public.

## Unraid amd64

1. Save `MangaOrganizer-unraid.xml` as `my-Yomifold-Server.xml` in `/boot/config/plugins/dockerMan/templates-user/` on the server. Open **Docker → Add Container** and select **Yomifold-Server** under user templates.
2. Select a dedicated local appdata directory writable by UID and GID `1654`. For a new directory, an administrator can create it with `install -d -m 0700 -o 1654 -g 1654 /mnt/user/appdata/manga-organizer`. Pick an existing manga folder and enter the first-run password before applying the template.
3. The template binds port `8787` to the Unraid host's loopback address. For a remote browser, forward it with `ssh -N -L 8787:127.0.0.1:8787 <user>@<unraid-host>` and open `http://127.0.0.1:8787` on your client. Clear the first-run password from the template after sign-in and apply the change.

For an offline Unraid install, load `MangaOrganizer-docker-amd64.tar.gz` on the host and use the Compose bundle with its offline image reference where the Docker Compose plugin is installed. The Unraid template uses the registry image.

## Upgrades and catalog setup

Builds installed before the GitHub repository rename need one manual update from the new Releases page. On Windows, run the new installer over the existing installation. The installer reuses the existing program folder, server settings and library database. Docker Compose and Unraid continue to use the `ghcr.io/desapoint/manga-organizer` image. [GitHub Releases](https://github.com/desapoint/yomifold-server/releases)

Container servers show an update notice when a new release is available. Use **View changelog** in **Tools → Maintenance → Software updates** to review the release before switching images. Copy the pinned image into **Repository** when editing the container in Unraid, then apply the change. In Docker Compose, set `MANGA_ORGANIZER_IMAGE` to that image in `.env` and run `docker compose up -d`. Keep the same `/config` volume and media mounts. When migrations are pending, the new server verifies a database and key backup and applies the migrations before serving the WebUI.

Stop the running server before replacing binaries or changing the image. Back up its data directory or config volume and retain it across reinstalls. Open **Library settings** to add, edit or remove library and import folders. The server saves changes in SQLite. Existing first-launch paths and `MANGA_ORGANIZER_LIBRARY_ROOTS__0`, `MANGA_ORGANIZER_LIBRARY_ROOTS__1` and later values are used when seeding the database configuration. For Docker, bind-mount each folder before selecting it in the WebUI.

For automation, merges to `main` publish development prereleases with versioned images and SHA-256 checksums. Pull requests and manual runs validate the same build without publishing. Physical Unraid, release signing and full platform qualification continue in the audit ledger. [Qualification matrix](https://github.com/desapoint/yomifold-server/blob/main/docs/source-audit/DEPLOYMENT-QUALIFICATION.md)
