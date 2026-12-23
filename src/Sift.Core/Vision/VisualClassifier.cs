using Sift.Core.Config;
using Sift.Core.Rules;

namespace Sift.Core.Vision;

public sealed class VisualClassifier(LazyOnnxSessionPool pool, SiftConfig config)
{
    public VisualPrediction ClassifyImageFile(string filePath)
    {
        using var tensor = ImageTensorPreprocessor.PreprocessFile(filePath);
        return ClassifyTensor(tensor);
    }

    public VisualPrediction ClassifyImageStream(Stream stream)
    {
        using var tensor = ImageTensorPreprocessor.PreprocessStream(stream);
        return ClassifyTensor(tensor);
    }

    /// <summary>
    /// Samples up to N pages from a .cbz/.cbr/.zip/.7z manga archive directly in memory
    /// and aggregates NSFW risk to separate Mangas/ vs Mangas/NSFW/.
    /// </summary>
    public VisualPrediction ClassifyMangaArchive(string archivePath, SniffedKind sniffed)
    {
        var ext = Path.GetExtension(archivePath);
        bool isExplicitComicArchive =
            ext.Equals(".cbz", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cbr", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cb7", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cbt", StringComparison.OrdinalIgnoreCase);

        var samples = ArchiveInspector.SampleImagesInMemory(
            archivePath,
            sniffed,
            config.Rules.SampleMangaArchivePages);

        if (samples.Count == 0)
        {
            return new VisualPrediction(
                isExplicitComicArchive ? config.Folders.Mangas : config.Folders.Archives,
                isExplicitComicArchive ? "Manga" : "Archive",
                isExplicitComicArchive ? "Comic archive (no readable sample pages)" : "Image archive (no readable sample pages)",
                0.85f,
                0f,
                isExplicitComicArchive,
                isExplicitComicArchive,
                new Dictionary<string, float>());
        }

        float maxNsfw = 0f;
        float maxR15 = 0f;
        int validPages = 0;
        int animeOrComicPages = 0;

        try
        {
            foreach (var ms in samples)
            {
                try
                {
                    var pred = ClassifyImageStream(ms);
                    validPages++;
                    if (pred.IsAnime || pred.IsComic)
                        animeOrComicPages++;
                    maxNsfw = Math.Max(maxNsfw, pred.NsfwScore);
                    if (pred.Scores.TryGetValue("r15", out var r15))
                        maxR15 = Math.Max(maxR15, r15);

                    // Early exit: if explicit comic archive and clearly NSFW, stop sampling
                    if (isExplicitComicArchive && maxNsfw >= config.Vision.AnimeR18Threshold)
                        break;
                }
                catch
                {
                    // Skip unreadable page entry
                }
            }
        }
        finally
        {
            foreach (var ms in samples) ms.Dispose();
        }

        var scores = new Dictionary<string, float>
        {
            ["sampled_pages"] = validPages,
            ["anime_or_comic_pages"] = animeOrComicPages,
            ["max_nsfw"] = maxNsfw,
            ["max_r15"] = maxR15
        };

        // Generic .zip/.7z full of real camera/travel photos (e.g. Google Takeout) is NOT a manga!
        if (!isExplicitComicArchive && validPages > 0 && animeOrComicPages * 2 < validPages)
        {
            if (maxNsfw >= config.Vision.RealNsfwThreshold)
            {
                return new VisualPrediction(
                    config.Folders.ImagesNsfwReal,
                    "Archive/NSFW-Real",
                    $"Photo archive NSFW ({validPages}p sampled, max={maxNsfw:P0})",
                    maxNsfw,
                    maxNsfw,
                    false,
                    false,
                    scores);
            }

            return new VisualPrediction(
                config.Folders.Archives,
                "Archive/Photos",
                $"Photo archive ({validPages}p sampled, real photos, max_nsfw={maxNsfw:P0})",
                1f - maxNsfw,
                maxNsfw,
                false,
                false,
                scores);
        }

        bool archiveIsNsfw = maxNsfw >= config.Vision.AnimeR18Threshold || maxR15 >= config.Vision.AnimeEcchiAsNsfwR15Threshold;
        if (archiveIsNsfw)
        {
            return new VisualPrediction(
                config.Folders.MangasNsfw,
                "Manga/NSFW",
                $"Manga archive NSFW ({validPages}p sampled, max={maxNsfw:P0}, r15={maxR15:P0})",
                Math.Max(maxNsfw, maxR15),
                Math.Max(maxNsfw, maxR15),
                true,
                true,
                scores);
        }

        return new VisualPrediction(
            config.Folders.Mangas,
            "Manga",
            $"Manga archive SFW ({validPages}p sampled, max_nsfw={maxNsfw:P0})",
            1f - maxNsfw,
            maxNsfw,
            true,
            true,
            scores);
    }

    private VisualPrediction ClassifyTensor(RentedImageTensor tensor)
    {
        var v = config.Vision;
        var f = config.Folders;
        var scores = new Dictionary<string, float>(10);
        Span<float> buf = stackalloc float[8];

        // Stage 1: Anime/2D vs Real Photo router (~2.8 ms, zero heap alloc)
        pool.RunProbs(SiftModelId.AnimeReal, tensor, buf);
        float pAnime = buf[0];
        float pReal = buf[1];
        scores["anime"] = pAnime;
        scores["real"] = pReal;

        if (pAnime < v.AnimeThreshold)
        {
            // Branch A: Real photo -> Marqo ViT-tiny NSFW detector
            pool.RunProbs(SiftModelId.NsfwGeneral, tensor, buf);
            float pNsfw = buf[0];
            float pSafe = buf[1];
            scores["marqo_nsfw"] = pNsfw;
            scores["marqo_safe"] = pSafe;

            if (pNsfw >= v.RealNsfwThreshold)
            {
                return new VisualPrediction(
                    f.ImagesNsfwReal,
                    "NSFW/Real",
                    $"Real NSFW (nsfw={pNsfw:P0})",
                    pNsfw,
                    pNsfw,
                    false,
                    false,
                    scores);
            }

            if (pNsfw >= v.RealReviewThreshold)
            {
                return new VisualPrediction(
                    f.ImagesReview,
                    "Review",
                    $"Real borderline NSFW (nsfw={pNsfw:P0})",
                    pNsfw,
                    pNsfw,
                    false,
                    false,
                    scores);
            }

            return new VisualPrediction(
                f.ImagesGeneral,
                "Image/General",
                $"Real SFW (safe={pSafe:P0})",
                pSafe,
                pNsfw,
                false,
                false,
                scores);
        }

        // Branch B: 2D / Anime / Manga (~5.8 ms combined for both MobileNetV3 heads)
        pool.RunProbs(SiftModelId.AnimeCls, tensor, buf);
        float p3d = buf[0];
        float pBangumi = buf[1];
        float pComic = buf[2];
        float pIllustration = buf[3];
        float pNotPainting = buf[4];

        scores["cls_3d"] = p3d;
        scores["cls_bangumi"] = pBangumi;
        scores["cls_comic"] = pComic;
        scores["cls_illustration"] = pIllustration;
        scores["cls_not_painting"] = pNotPainting;

        pool.RunProbs(SiftModelId.AnimeRating, tensor, buf);
        float pSafe2d = buf[0];
        float pR15 = buf[1];
        float pR18 = buf[2];

        scores["safe"] = pSafe2d;
        scores["r15"] = pR15;
        scores["r18"] = pR18;

        // Smart early-exit: skip Marqo ViT (~15 ms) whenever anime_rating already decides cleanly
        // (clearly safe, clearly R18, or clearly ecchi R15). Only consult Marqo on ambiguous cases!
        float effectiveNsfw = pR18;
        bool alreadyDecidedByAnimeRating =
            pSafe2d >= 0.88f ||
            pR18 >= v.AnimeR18Threshold ||
            pR15 >= v.AnimeEcchiAsNsfwR15Threshold;

        if (v.AnimeEnsembleMarqoWeight > 0f && !alreadyDecidedByAnimeRating)
        {
            pool.RunProbs(SiftModelId.NsfwGeneral, tensor, buf);
            float marqoNsfw = buf[0];
            scores["marqo_nsfw"] = marqoNsfw;

            float w = Math.Clamp(v.AnimeEnsembleMarqoWeight, 0f, 1f);
            float animeNsfwSignal = Math.Clamp(pR18 + 0.55f * pR15, 0f, 1f);
            effectiveNsfw = Math.Max(pR18, (1f - w) * animeNsfwSignal + w * marqoNsfw);
        }

        scores["effective_nsfw"] = effectiveNsfw;

        bool isComic = pComic >= v.ComicThreshold;
        bool isNsfw = effectiveNsfw >= v.AnimeR18Threshold || pR15 >= v.AnimeEcchiAsNsfwR15Threshold;
        bool isReview = !isNsfw && (pR15 >= v.AnimeR15ReviewThreshold || effectiveNsfw >= v.RealReviewThreshold);

        if (isComic)
        {
            if (isNsfw)
            {
                return new VisualPrediction(
                    f.MangaPagesNsfw,
                    "Manga/NSFW",
                    $"Manga page NSFW/ecchi (comic={pComic:P0}, nsfw={effectiveNsfw:P0}, r15={pR15:P0})",
                    Math.Max(effectiveNsfw, pR15),
                    Math.Max(effectiveNsfw, pR15),
                    true,
                    true,
                    scores);
            }

            if (isReview)
            {
                return new VisualPrediction(
                    f.ImagesReview,
                    "Review",
                    $"Manga page borderline (comic={pComic:P0}, r15={pR15:P0})",
                    Math.Max(pR15, effectiveNsfw),
                    effectiveNsfw,
                    true,
                    true,
                    scores);
            }

            return new VisualPrediction(
                f.MangaPages,
                "Manga/Page",
                $"Manga page SFW (comic={pComic:P0}, safe={pSafe2d:P0})",
                pComic,
                effectiveNsfw,
                true,
                true,
                scores);
        }

        if (isNsfw)
        {
            return new VisualPrediction(
                f.ImagesNsfwAnime,
                "NSFW/Anime",
                $"Anime/2D NSFW/ecchi (r18={pR18:P0}, r15={pR15:P0}, eff={effectiveNsfw:P0})",
                Math.Max(effectiveNsfw, pR15),
                Math.Max(effectiveNsfw, pR15),
                true,
                false,
                scores);
        }

        if (isReview)
        {
            return new VisualPrediction(
                f.ImagesReview,
                "Review",
                $"Anime/2D borderline (r15={pR15:P0}, eff={effectiveNsfw:P0})",
                Math.Max(pR15, effectiveNsfw),
                effectiveNsfw,
                true,
                false,
                scores);
        }

        if (pNotPainting >= v.NotPaintingThreshold)
        {
            return new VisualPrediction(
                f.ImagesGraphicsUi,
                "Graphic/UI",
                $"UI / Logo / Graphic (not_painting={pNotPainting:P0})",
                pNotPainting,
                effectiveNsfw,
                true,
                false,
                scores);
        }

        string styleTag = pBangumi >= pIllustration && pBangumi >= p3d ? "Anime/Frame"
            : p3d >= pIllustration ? "Anime/3D"
            : "Anime/Illustration";

        return new VisualPrediction(
            f.ImagesAnime,
            styleTag,
            $"{styleTag} SFW (safe={pSafe2d:P0})",
            Math.Max(pIllustration, Math.Max(pBangumi, p3d)),
            effectiveNsfw,
            true,
            false,
            scores);
    }
}
