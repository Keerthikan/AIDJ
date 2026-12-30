using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AIDJ.Core.Services
{
    public class MusicLibraryService
    {
        private readonly TrackAnalysisService _analysisService;

        public MusicLibraryService(TrackAnalysisService analysisService)
        {
            _analysisService = analysisService ?? throw new ArgumentNullException(nameof(analysisService));
        }

        public List<TrackData> LoadLibrary(string libraryPath)
        {
            if (string.IsNullOrWhiteSpace(libraryPath))
                throw new ArgumentException("Library path must be provided", nameof(libraryPath));

            if (!Directory.Exists(libraryPath))
                throw new DirectoryNotFoundException($"Library path not found: {libraryPath}");

            var files = Directory.GetFiles(libraryPath)
                .Where(f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var library = new List<TrackData>();

            foreach (var file in files)
            {
                // Preserve the original console output behavior: show each track being analyzed
                Console.Write($"[Processing] {Path.GetFileName(file)}... ");

                var data = _analysisService.AnalyzeTrack(file);
                library.Add(data);

                Console.WriteLine("Ready.");
            }

            return library;
        }
    }
}
