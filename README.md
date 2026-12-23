# Sift (.NET 11 NativeAOT + Stripped ONNX)

Organizador local de ficheros ultraligero, 100% offline y endurecido en **C# / .NET 11 NativeAOT**. Diseñado para clasificar descargas a máxima velocidad y consumir **0.0 MB de RAM en reposo** mediante `systemd.path` y aislamiento del motor de visión en un subproceso efímero.

- **Modelos ONNX stripeados (37 MB totales):** [`polaper/sift-onnx-models`](https://huggingface.co/polaper/sift-onnx-models)
- **Código fuente:** [`AlPeFe/sift`](https://github.com/AlPeFe/sift)

## Qué clasifica

1. **Capa determinista (~0.06 ms, 0 modelos ONNX cargados):**
   - **Magic-byte sniffer sin asignaciones** (`stackalloc` + `ReadOnlySpan<byte>`).
   - **ROMs agrupadas por consola** (Switch, 3DS, NDS, GBA, GB/GBC, SNES, NES, N64, GameCube/Wii, PlayStation, PSP, Sega, parches `.xdelta`/`.ips`/`.bps`) + **inspección binaria de cabeceras ISO9660/El Torito** (distingue ISOs de PSP/PS1/PS2/Wii/GC frente a ISOs arrancables de Windows/Linux sin depender del nombre).
   - **Fotos de tu cámara** con lector EXIF/PNG/WebP/RAW propio en `Span<byte>` (0 dependencias externas, `cameraModelAllowlist` configurable) + **Capturas de pantalla**.
   - **Inspección de archivos comprimidos en memoria sin descomprimir** (`.zip`, `.cbz`, `.cbr`, `.7z`, `.rar`): detecta ROMs dentro de ZIPs y diferencia álbumes de fotos reales en ZIP frente a mangas `.cbz`/`.cbr`/`.zip`.
   - **Categorías extra:** `Videos/`, `Audio/`, `Documentos/`, `Instaladores/`, `Modelos-IA/` (`.gguf`, `.safetensors`, `.onnx`), `Torrents/`, `Imagenes/Graficos-UI/` (`.svg`, logos/UI), `Comprimidos/`.

2. **Capa visual 100% ONNX (modelos stripeados a medida en [`polaper/sift-onnx-models`](https://huggingface.co/polaper/sift-onnx-models)):**
   - Una sola decodificación nativa SIMD (`SkiaSharp` + *scaled DCT decode*) + LUT `byte -> float [-1, 1]` en `ArrayPool<float>.Shared`, compartida entre los 4 modelos (`float32[1, 3, 384, 384]` → `probs`).
   - `anime_real.onnx` (8.5 MB, ~2.8 ms) → enruta **foto real** vs **2D/anime/manga**.
   - `nsfw_general.onnx` (11.6 MB, ~15.8 ms) → Marqo ViT-tiny para **NSFW Real** y *ensemble* selectivo en casos ambiguos.
   - `anime_cls.onnx` (8.5 MB, ~2.7 ms) + `anime_rating.onnx` (8.5 MB, ~3.3 ms) → separa **Mangas/Páginas** (`SFW` y `NSFW`), **Anime/Ilustraciones**, **Gráficos/UI** y **NSFW/Ecchi Anime**.
   - **Muestreo de mangas `.cbz`/`.cbr`/`.zip` en memoria** (hasta 3 páginas sin extraer a disco).

3. **Eficiencia en memoria (A + B + C):**
   - **A (`EnableCpuMemArena = false`):** reduce el pico activo de los 4 modelos a **~169 MB** (o ~114 MB en ráfagas típicas).
   - **B (`--vision-worker` aislado):** el demonio `watch` padre nunca hace `dlopen` de `libonnxruntime.so` ni `libSkiaSharp.so` (~20 MB fijos); lanza un worker efímero durante la ráfaga y lo recoge al acabar.
   - **C (`systemd.path` + `--exit-after-idle`):** vigila 1, 3 o 20 carpetas en **0.0 MB de RAM en reposo** (0 procesos vivos), arranca en **~2.2 ms** al llegar un fichero y vuelve a **0.0 MB** al terminar la ráfaga.

4. **Seguridad:**
   - Verificación **SHA-256 *fail-closed*** contra `manifest.json` antes de cargar cualquier `.onnx`.
   - Protección contra **Zip Bombs** (lectura acotada a 25 MB/página, 50 MB total) e **Image/Pixel-Flood Bombs** (`<= 20,000 px`, `<= 100 MP`).
   - Rechazo de **symlinks y FIFOs** vía Linux `statx(AT_SYMLINK_NOFOLLOW)`, confinamiento anti **path traversal** (incluyendo directorios symlink), escape `systemd.syntax`, sanitizado anti-ANSI, permisos `0600`/`0700` y `NoNewPrivileges=yes`.
   - Protección contra **duplicados exactos** por SHA-256 + journal JSONL con `sift undo`.

## Instalación rápida en Linux (sin `sudo`)

```bash
git clone https://github.com/AlPeFe/sift.git
cd sift
# Compila NativeAOT (.NET 11), descarga los modelos stripeados desde Hugging Face
# e instala en ~/.local/ + systemd --user (0.0 MB en idle):
./install.sh --watch ~/Descargas --enable

# Varias carpetas a la vez:
./install.sh --watch ~/Descargas --watch ~/Capturas --enable

# Desinstalar limpio (no toca tus ficheros organizados):
./uninstall.sh
```

También incluye [packaging/arch/PKGBUILD](packaging/arch/PKGBUILD) para Arch / CachyOS.

## Uso por CLI

```bash
# Simular sin mover nada
sift scan ~/Descargas

# Organizar y registrar lote para undo
sift organize ~/Descargas

# Deshacer el último lote
sift undo

# Vigilar manualmente (usa `watchTargets` de ~/.config/sift/config.json)
sift watch

# Diagnóstico detallado (magic, EXIF, scores ONNX)
sift inspect archivo.jpg

# Benchmark de latencia y RSS
sift bench ~/Descargas --runs 20
```

## Reproducir el stripeado de los modelos ONNX

```bash
uv run tools/strip_models.py
```
