// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.CommandLine;
using System.Text.Json;
using VDF.CLI.Actions;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	internal static class MarkCommand {
		internal static Command Build() {
			var cmd = new Command("mark",
				"Read a JSON results file and mark files for deletion based on a strategy.\n\n" +
				"WARNING: Automatic deletion is not recommended. Always use --dry-run first to review what would be deleted.");

			var inputOpt = new Option<FileInfo>("--input", "-i") {
				Description = "Path to a JSON results file produced by scan-and-compare --format json.",
				Required = true
			};
			var strategyOpt = new Option<Strategy>("--strategy") {
				Description = $"Selection strategy: {string.Join(", ", StrategyParser.Names)}.",
				Required = true,
				CustomParser = StrategyParser.Parse
			};
			var dryRunOpt = new Option<bool>("--dry-run") {
				Description = "Print which files would be deleted without deleting anything (default).",
				DefaultValueFactory = _ => true
			};
			var deleteOpt = new Option<bool>("--delete") {
				Description = "Move files to the system recycle bin / trash."
			};
			var deletePermanentOpt = new Option<bool>("--delete-permanent") {
				Description = "Permanently delete files. WARNING: irreversible."
			};

			cmd.Options.Add(inputOpt);
			cmd.Options.Add(strategyOpt);
			cmd.Options.Add(dryRunOpt);
			cmd.Options.Add(deleteOpt);
			cmd.Options.Add(deletePermanentOpt);

			cmd.SetAction(async (parseResult, ct) => {
				var inputFile = parseResult.GetValue(inputOpt)!;
				if (!inputFile.Exists) {
					Console.Error.WriteLine($"Error: input file not found: {inputFile.FullName}");
					return 1;
				}

				List<DuplicateItem>? duplicates;
				try {
					await using var stream = inputFile.OpenRead();
					// The JSON is an array of groups, each with an Items array
					var groups = await JsonSerializer.DeserializeAsync(stream, Output.CliJsonContext.Default.ListDuplicateGroup, ct);
					duplicates = groups?.SelectMany(g => g.Items).ToList();
				}
				catch (Exception ex) {
					Console.Error.WriteLine($"Error reading results file: {ex.Message}");
					return 1;
				}

				if (duplicates == null || duplicates.Count == 0) {
					// A valid but empty results file is a no-op, not a failure.
					Console.Error.WriteLine("No duplicates found in the results file.");
					return 0;
				}

				var strategy = parseResult.GetValue(strategyOpt);
				var marked = DeletionStrategy.SelectForDeletion(duplicates, strategy);

				bool doPermanent = parseResult.GetValue(deletePermanentOpt);
				bool doDelete = parseResult.GetValue(deleteOpt) || doPermanent;
				bool dryRun = !doDelete || parseResult.GetValue(dryRunOpt);

				int failed = await ExecuteDeletion(duplicates, marked, dryRun, doPermanent);
				return failed > 0 ? 1 : 0;
			});

			return cmd;
		}

		/// <summary>The files that stay next to the one to keep of their group, because it cannot take their place.</summary>
		internal static int CountWithoutMatch(IEnumerable<DuplicateItem> marked, ILookup<Guid, DuplicateItem> staying) =>
			marked.Select(item => item.GroupId).Distinct().Sum(id =>
				Math.Max(0, QualityRanker.SplitGroup(staying[id].ToList(), item => item, files => files[0], _ => true).Keep.Count - 1));

		/// <summary>Returns the number of files that were to be deleted but are still there (0 in dry-run).</summary>
		/// <param name="duplicates">The complete groups, to check that one of the other files is still there.</param>
		internal static async Task<int> ExecuteDeletion(IEnumerable<DuplicateItem> duplicates, IReadOnlyList<DuplicateItem> marked,
			bool dryRun, bool permanent, DiskDeletion.FileOperations? files = null, int countdown = 3) {
			if (marked.Count == 0) {
				Console.Error.WriteLine("No files selected for deletion by the chosen strategy.");
				return 0;
			}

			var isMarked = new HashSet<DuplicateItem>(marked);
			var staying = duplicates.Where(item => !isMarked.Contains(item)).ToLookup(item => item.GroupId);
			int withoutMatch = CountWithoutMatch(marked, staying);
			if (withoutMatch > 0)
				Console.Error.WriteLine($"{withoutMatch} more file(s) of these groups stay, because they do not match the file that is kept.");

			if (!dryRun) {
				Console.Error.WriteLine();
				Console.Error.WriteLine("WARNING: Automatic deletion is not recommended.");
				Console.Error.WriteLine($"         {marked.Count} file(s) will be {(permanent ? "permanently deleted" : "moved to trash")}.");
				Console.Error.WriteLine($"         This action cannot be undone. Proceeding in {countdown} seconds... (Ctrl+C to abort)");
				await Task.Delay(TimeSpan.FromSeconds(countdown));
			}

			var mode = permanent ? DiskDeletion.Mode.Permanently : DiskDeletion.Mode.Trash;
			int deleted = 0, missing = 0, withoutTrash = 0, notDeleted = 0;
			DiskDeletion.Run(marked, mode,
				item => item.Path, item => DiskDeletion.KeptFor(item, staying[item.GroupId], mode), (item, result) => {
					switch (result.Outcome) {
					case DiskDeletion.Outcome.Deleted:
						deleted++;
						if (dryRun)
							Console.WriteLine($"[dry-run] would delete: {item.Path}");
						else
							Console.Error.WriteLine($"{(permanent || result.Message != null ? "Deleted" : "Moved to trash")}: {item.Path}{(result.Message is { } note ? $" ({note})" : string.Empty)}");
						break;
					case DiskDeletion.Outcome.Missing:
						missing++;
						Console.Error.WriteLine($"Not found: {item.Path}");
						break;
					case DiskDeletion.Outcome.NoTrash:
						withoutTrash++;
						notDeleted++;
						Console.Error.WriteLine($"Not deleted, there is no trash for it: {item.Path}");
						break;
					case DiskDeletion.Outcome.LastCopy:
						notDeleted++;
						Console.Error.WriteLine($"Not deleted, no other copy of it was found: {item.Path}");
						break;
					default:
						notDeleted++;
						Console.Error.WriteLine($"Failed to delete '{item.Path}': {result.Message}");
						break;
					}
				}, dryRun: dryRun, files: files);

			if (dryRun) {
				Console.Error.WriteLine($"[dry-run] {deleted} file(s) would be deleted. Use --delete or --delete-permanent to proceed.");
				return 0;
			}
			Console.Error.WriteLine($"Done. {deleted} {(permanent ? "deleted" : "moved to trash")}, {notDeleted} not deleted, {missing} not found.");
			if (withoutTrash > 0)
				Console.Error.WriteLine("Network drives and some other drives have no trash. Use --delete-permanent to delete their files for good.");
			return notDeleted;
		}
	}
}
