# Jellyfin Xtream – buffer-udgave (0.8.1.100)

Baseret på Jellyfin.Xtream 0.8.1.0 af Kevinjil (GPL-3.0). Ændringer:

- **Reserve/forsinkelse:** Live-kanaler afspilles N sekunder bag live. Hvis udbyderen hakker eller dropper ud kortere end N sekunder, mærker du det ikke.
- **Tempo efter videoens egne tidsstempler (PCR):** Reserven bliver på serveren og drænes ikke af afspilleren.
- **Automatisk genforbindelse,** når udbyderen lukker forbindelsen (før stoppede kanalen bare).
- **Ingen "Reader cannot keep up"-fejl:** Hvis en afspiller falder bagud, hopper den frem i stedet for at gå ned.
- **Indstillinger** på pluginets første fane (under "Buffer"):
  - *Reserve / start delay* (standard 30 s, sæt 120 for 2 min). Kanalskift tager så lang tid + ca. 2 s.
  - *Buffer length* (standard 120 s).
  - *Max channel bitrate* (standard 12 Mbit/s), bruges kun til at beregne hukommelsesforbruget.

Hukommelse pr. kanal ≈ buffer length × bitrate ÷ 8 (120 s × 12 Mbit/s ≈ 180 MB).

## Installation via repository (nemmest)
1. Jellyfin → Dashboard → Plugins → Repositories → **+**
2. URL: `https://raw.githubusercontent.com/<DIT-BRUGERNAVN>/jellyfin-xtream-buffer/master/manifest.json`
3. **Fjern Kevinjils Xtream-repository**, ellers kan en ny officiel version overskrive buffer-udgaven.
4. Catalog → Live TV → Jellyfin Xtream → installér **0.8.1.100** → genstart Jellyfin.

## Installation på Ultra.cc (manuelt alternativ)
1. Upload zip-filen til din hjemmemappe (SFTP/FileZilla).
2. SSH ind og kør:
   ```
   unzip Jellyfin.Xtream-buffer.zip -d xtream-buffer && cd xtream-buffer && bash byg-og-installer.sh
   ```
3. Genstart Jellyfin i UCP.
