// SPDX-License-Identifier: MIT
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
﻿using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using Spectre.Console;
using Spectre.Console.Cli;
using CXEX.Build.Engines;
using CXEX.Build.Emitters;

namespace CXEX.CLI.Commands;

public class ImageCommand : Command<ImageCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandOption("--out <PATH>")]
        [Description("Path to the output disk image")]
        public string OutputPath { get; set; } = string.Empty;

        [CommandOption("--size-mb <SIZE>")]
        [DefaultValue(64)]
        public int SizeMb { get; set; }

        [CommandOption("--stage1 <PATH>")]
        public string? Stage1 { get; set; }

        [CommandOption("--stage2 <PATH>")]
        public string? Stage2 { get; set; }

        [CommandOption("--kernel <PATH>")]
        public string? Kernel { get; set; }

        [CommandOption("--boot-mb <SIZE>")]
        [DefaultValue(8)]
        public int BootMb { get; set; }

        [CommandOption("--stage <NAME=PATH>")]
        public string[]? StageFiles { get; set; }

        // every file under DIR, staged as NAME/<its path under DIR>, in ordinal
        // order of that path (the time zones: System/Zones=build/zones)
        [CommandOption("--stage-dir <NAME=DIR>")]
        public string[]? StageDirs { get; set; }
    }

    protected override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(settings.OutputPath))
        {
            AnsiConsole.MarkupLine("[red]Error:[/] --out path is required.");
            return 1;
        }

        AnsiConsole.Status()
            .Start($"Compiling Disk Image {settings.OutputPath}...", ctx =>
            {
                // 1. Read Boot Binaries
                byte[]? stage1 = string.IsNullOrEmpty(settings.Stage1) ? null : File.ReadAllBytes(settings.Stage1);
                byte[]? stage2 = string.IsNullOrEmpty(settings.Stage2) ? null : File.ReadAllBytes(settings.Stage2);
                byte[]? kernel = string.IsNullOrEmpty(settings.Kernel) ? null : File.ReadAllBytes(settings.Kernel);

                // 2. Read Stage Payload Files (XSTG)
                var stagedFiles = new List<StagedFile>();
                int stagedBytes = 0;

                if (settings.StageFiles != null)
                {
                    foreach (var spec in settings.StageFiles)
                    {
                        var parts = spec.Split('=');
                        if (parts.Length != 2)
                        {
                            AnsiConsole.MarkupLine($"[yellow]Warning:[/] Ignoring malformed stage file '{spec}'. Expected NAME=PATH.");
                            continue;
                        }

                        var fileData = File.ReadAllBytes(parts[1]);
                        stagedFiles.Add(new StagedFile { Name = parts[0], Data = fileData });
                        stagedBytes += (fileData.Length + 511) / 512 * 512;   // each file starts on a sector
                    }
                }

                foreach (var spec in settings.StageDirs ?? Array.Empty<string>())
                {
                    var parts = spec.Split('=');
                    if (parts.Length != 2 || !Directory.Exists(parts[1]))
                        throw new DirectoryNotFoundException($"--stage-dir '{spec}': expected NAME=DIR, an existing directory");
                    var files = Directory.GetFiles(parts[1], "*", SearchOption.AllDirectories)
                        .Select(p => (Rel: Path.GetRelativePath(parts[1], p).Replace(Path.DirectorySeparatorChar, '/'), Path: p))
                        .OrderBy(x => x.Rel, StringComparer.Ordinal);
                    foreach (var (rel, path) in files)
                    {
                        var fileData = File.ReadAllBytes(path);
                        stagedFiles.Add(new StagedFile { Name = parts[0].TrimEnd('/') + "/" + rel, Data = fileData });
                        stagedBytes += (fileData.Length + 511) / 512 * 512;
                    }
                }

                int stage2Bytes = stage2?.Length ?? 0;

                // 3. Math Out The Geometry (aligning partitions to 1MB)
                var map = DiskGeometryEngine.CalculateLayout(settings.SizeMb, settings.BootMb, stage2Bytes, stagedBytes,
                                                             XBPTImageWriter.ManifestSectors(stagedFiles.Count));

                // 4. Emit The Final Image
                XBPTImageWriter.WriteImage(settings.OutputPath, map, stage1, stage2, kernel, stagedFiles);
            });

        AnsiConsole.MarkupLine($"[green]SUCCESS:[/] Wrote bootable image to [cyan]{settings.OutputPath}[/] ({settings.SizeMb} MB)");
        return 0;
    }
}