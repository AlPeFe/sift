<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/repo-card-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="assets/repo-card-light.png">
  <img alt="sift: local file organizer in .NET 11 NativeAOT" src="assets/repo-card-dark.png">
</picture>

<p align="center">
  <a href="https://huggingface.co/polaper/sift-onnx-models"><strong>ONNX models</strong> (<code>polaper/sift-onnx-models</code>)</a> ·
  <a href="config.example.json"><code>config.example.json</code></a> ·
  <a href="install.sh"><code>install.sh</code></a> ·
  <a href="packaging/arch/PKGBUILD"><code>PKGBUILD</code></a> ·
  <a href="LICENSE"><code>MIT</code></a>
</p>

Local file organizer for Linux, compiled with .NET 11 NativeAOT. It sorts downloads through a cascade of deterministic rules and 4 stripped ONNX models, with no GPU and no external APIs, and uses 0.0 MB of RAM at rest through `systemd.path`.

<p align="center">
  <a href="assets/trailer.mp4"><img alt="sift trailer: an archivist scans, stamps and files floppy disks into labelled drawers" src="assets/trailer.gif" width="560"></a>
  <br>
  <sub><a href="assets/trailer.mp4">Watch the trailer with sound</a> (28 s). Music: "Night in Venice" by Kevin MacLeod (<a href="https://incompetech.com">incompetech.com</a>), <a href="https://creativecommons.org/licenses/by/4.0/">CC BY 4.0</a>, tempo adjusted and edited.</sub>
</p>

---

## Architecture and memory cycle

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/architecture-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="assets/architecture-light.png">
  <img alt="sift classification cascade and measured RAM cycle" src="assets/architecture-dark.png">
</picture>

`sift` settles everything deterministic in microseconds first, and only loads vision models when a file needs them.

1. **Deterministic layer (0.06 ms p50, 0 models loaded).** Reads the first 64 bytes of the file with `stackalloc`, extracts EXIF/PNG/WebP/RAW metadata with its own `Span<byte>` parser, inspects ISO9660/El Torito binary headers, and reads the internal index of `.zip`, `.cbz`, `.cbr` and `.7z` without extracting to disk.
2. **ONNX vision layer (4 models, 37.0 MB on disk).** Decodes and scales each image once to `384x384` with SkiaSharp over an `ArrayPool<float>` buffer, and shares that tensor between the models it needs. In `.cbz`, `.cbr` and image `.zip` files it samples up to 3 pages in RAM to tell manga from real photo albums and to separate NSFW content.
3. **Memory isolation at rest.** In `watch`, the parent process never loads `libonnxruntime.so` or `libSkiaSharp.so` (a steady ~20 MB). When images arrive it starts a `--vision-worker` subprocess with `EnableCpuMemArena = false` and closes it when the burst ends. With `systemd.path` and `--exit-after-idle` the parent exits too, leaving 0 processes and 0.0 MB of RAM.

---

## What it sorts

| Type | How | Destination folders |
| :--- | :--- | :--- |
| ROMs and patches | Extensions per console, binary headers (`PFS0`, `MComprHD`, `PSP GAME`, `PLAYSTATION`, `Wii`/`GC`) and `.zip`/`.7z` inspection | `ROMs/<Console>` |
| Camera photos | RAW formats (`.arw`, `.cr3`, `.nef`, `.dng`, `.raf`) and EXIF, with an optional `cameraModelAllowlist` | `Fotos-Camara` |
| Screenshots and graphics | Name patterns, `Software` metadata from capture tools, `.svg` and the `not_painting` class | `Capturas`, `Imagenes/Graficos-UI` |
| Images and NSFW (real and 2D) | `anime_real` router plus `nsfw_general`, or `anime_cls` and `anime_rating` (ecchi and NSFW together) | `Imagenes/General`, `Imagenes/Anime`, `Imagenes/NSFW/Real`, `Imagenes/NSFW/Anime`, `Imagenes/Revisar` |
| Manga and loose pages | `comic` class on images and in-memory sampling of `.cbz`, `.cbr` and `.zip` | `Mangas`, `Mangas/NSFW`, `Mangas/Paginas`, `Mangas/Paginas/NSFW` |
| Everything else | Magic bytes, El Torito headers and extensions | `Videos`, `Audio`, `Documentos`, `Instaladores`, `Modelos-IA`, `Torrents`, `Comprimidos` |

Default folder names are in Spanish. Rename any of them in the `folders` section of the config; see [config.example.json](config.example.json).

By default, files are sorted into subfolders of the folder they were found in: a PDF in `~/Downloads` goes to `~/Downloads/Documentos`. Set `destinationRoot` in the config to create the category folders somewhere else and send everything there.

---

## Stripped ONNX models

Hosted at [polaper/sift-onnx-models](https://huggingface.co/polaper/sift-onnx-models) and reproducible with [tools/strip_models.py](tools/strip_models.py). They all share the input `image: float32[1, 3, 384, 384]` in `[-1, 1]` and the output `probs: float32[1, N]` with `Softmax` fused in.

| Model | Role | Original | Stripped | CPU | Max drift |
| :--- | :--- | ---: | ---: | ---: | ---: |
| `anime_real.onnx` | Real photo versus 2D/anime | 16.82 MB | 8.48 MB | 2.8 ms | 0.00094 |
| `anime_cls.onnx` | `3d`, `bangumi`, `comic`, `illustration`, `not_painting` | 16.84 MB | 8.49 MB | 2.7 ms | 0.00158 |
| `anime_rating.onnx` | `safe`, `r15`, `r18` | 16.83 MB | 8.48 MB | 3.3 ms | 0.00063 |
| `nsfw_general.onnx` | `nsfw`, `safe` (Marqo ViT-tiny) | 22.45 MB | 11.56 MB | 15.8 ms | 0.00033 |
| **Total** | | **72.94 MB** | **37.00 MB** | | **< 0.16%** |

---

## Measured performance

Measured on Linux x86-64 (12 threads, AVX-512) with the 8.7 MB NativeAOT binary.

| Metric | Value |
| :--- | :--- |
| Cold start (`sift --help`) | 2.17 ms |
| Fast path p50 (rules and EXIF) | 0.06 ms |
| Full cold scan of 193 real files | 2.23 s (86.6 files/s) |
| RAM at rest with `systemd.path` | 0.0 MB (0 processes) |
| RAM of the `watch` parent (no ONNX or Skia) | 19.9 MB |
| RAM during an active burst (parent plus isolated worker) | 134.7 MB |
| Peak with all 4 models loaded at once | 169.1 MB |

---

## Install

Building from source needs the .NET 11 SDK. The installer works in `~/.local` without `sudo` and downloads the stripped models from Hugging Face if they are not in `models/`.

```bash
git clone https://github.com/AlPeFe/sift.git
cd sift

# Installs the NativeAOT binary, models, XDG config and systemd.path (0.0 MB when idle)
./install.sh --watch ~/Downloads --enable

# Sort into another folder: categories are created inside ~/Sorted
./install.sh --watch ~/Downloads --dest ~/Sorted --enable

# Several folders at once
./install.sh --watch ~/Downloads --watch ~/Screenshots --enable

# Uninstall (leaves your sorted files alone)
./uninstall.sh
```

On Arch and CachyOS you can build a package from [packaging/arch/PKGBUILD](packaging/arch/PKGBUILD) with `makepkg -si`.

---

## Quick start

```bash
# Preview without moving anything
sift scan ~/Downloads

# Sort, and record the batch in the journal so it can be undone
sift organize ~/Downloads

# Revert the last batch
sift undo

# Watch the folders listed in watchTargets (~/.config/sift/config.json)
sift watch

# Inspect one file (magic bytes, EXIF and ONNX probabilities)
sift inspect file.jpg

# Measure latency and the RAM cycle
sift bench ~/Downloads --runs 20
```

Minimal example in `~/.config/sift/config.json`, with the folders to watch and the folder to sort into:

```json
{
  "destinationRoot": "~/Sorted",
  "watchTargets": [
    { "source": "~/Downloads" },
    { "source": "~/Screenshots" }
  ]
}
```

`destinationRoot` must be absolute or start with `~/`, and is created if missing. Leave it empty to sort inside each watched folder. A `destination` on a single watch target overrides it for that folder.

After editing `watchTargets`, regenerate `sift.path` with:

```bash
sift install-service && systemctl --user daemon-reload && systemctl --user restart sift.path
```

---

## Security

- *Fail-closed* SHA-256 check of every `.onnx` against `models/manifest.json` before ONNX Runtime sees it.
- Symlinks, FIFOs and devices are rejected with Linux `statx(AT_SYMLINK_NOFOLLOW)` before any file is opened.
- Strict confinement inside the destination folder: `..`, absolute paths and symlinked destination directories are blocked.
- Protection against zip bombs (hard limit of 25 MB per page and 50 MB per sampled archive) and image bombs (`<= 20,000 px`, `<= 100 MP`).
- Exact duplicate detection by SHA-256, `0600` permissions on journal and config, `systemd.syntax` escaping, `NoNewPrivileges=yes` and ANSI sanitizing in console output.

---

## License

`sift` code is under the [MIT](LICENSE) license. The derived models in [polaper/sift-onnx-models](https://huggingface.co/polaper/sift-onnx-models) keep the original licenses from Marqo (Apache-2.0) and DeepGHS (MIT and OpenRAIL).
