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

using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace VDF.Core.Utils {
	/// <summary>
	/// Moves files to the trash of their drive. Nothing is ever deleted for good here: what the trash does not
	/// take stays where it is and is reported as <see cref="Status.NoTrash"/>, so the user can be asked.
	/// </summary>
	internal static class Trash {
		internal enum Status { Failed, NoTrash, Moved }
		internal readonly record struct Result(Status Status, string? Message = null);

		/// <summary>One result per path, in the same order.</summary>
		internal static IReadOnlyList<Result> Move(IReadOnlyList<string> paths) =>
			OperatingSystem.IsWindows()
				? WindowsRecycleBin.Move(paths)
				: paths.Select(path => new Result(FileUtils.MoveToTrash(path) ? Status.Moved : Status.NoTrash)).ToList();
	}

	/// <summary>
	/// The recycle bin through IFileOperation. SHFileOperation deletes for good, without a word, when the drive
	/// has no bin (network and substituted drives) or the path is too long, and a single such file has that
	/// effect on every other file of the same call.
	/// </summary>
	[SupportedOSPlatform("windows")]
	internal static partial class WindowsRecycleBin {
		internal static IReadOnlyList<Trash.Result> Move(IReadOnlyList<string> paths) {
			var requests = paths.Select(path => new Request(Path.GetFullPath(path))).ToList();
			string? error = null;
			// The shell wants a single-threaded apartment, and its objects released on the thread that made them.
			var thread = new Thread(() => {
				try {
					foreach (var drive in requests.GroupBy(r => Path.GetPathRoot(r.Path), StringComparer.OrdinalIgnoreCase))
						MoveFromOneDrive(drive.Key ?? string.Empty, drive.ToList());
				}
				catch (Exception ex) { error = ex.Message; }
			}) { IsBackground = true, Name = "Recycle bin" };
			thread.SetApartmentState(ApartmentState.STA);
			thread.Start();
			thread.Join();
			return requests.Select(r => r.Result ?? new Trash.Result(Trash.Status.Failed, error ?? "the shell did not move the file to the recycle bin")).ToList();
		}

		static void MoveFromOneDrive(string root, List<Request> requests) {
			foreach (var request in requests)
				if (GetFileSize(request.Path) > GetLargestFile(request.Path))
					request.Result = new(Trash.Status.NoTrash);
			requests.RemoveAll(r => r.Result != null);
			if (requests.Count == 0)
				return;

			Perform(requests);
			// The bin is a matter of the whole network drive, so there is no point in trying file by file.
			if (requests.Exists(r => r.Refused) && IsNetworkDrive(root))
				foreach (var request in requests)
					request.Result ??= new(Trash.Status.NoTrash);
			// Elsewhere one refused file stopped the batch before anything was deleted. Each file gets its own answer.
			foreach (var request in requests.Where(r => r.Result == null)) {
				if (requests.Count > 1) {
					request.Refused = false;
					Perform([request]);
				}
				if (request.Refused)
					request.Result = new(Trash.Status.NoTrash);
			}
		}

		static bool IsNetworkDrive(string root) {
			if (root.StartsWith(@"\\", StringComparison.Ordinal))
				return true;
			try { return new DriveInfo(root).DriveType == DriveType.Network; }
			catch (ArgumentException) { return false; }
		}

		static long GetFileSize(string path) {
			try { return new FileInfo(path).Length; }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
		}

		/// <summary>
		/// The size of the largest file the bin of a drive takes, 0 when the bin is turned off. Windows deletes a
		/// larger file for good, and unlike for a drive without a bin it does not say so beforehand.
		/// </summary>
		static long GetLargestFile(string path) {
			const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";
			const string Policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
			if (IsSet(Registry.CurrentUser, Policies, "NoRecycleFiles") || IsSet(Registry.LocalMachine, Policies, "NoRecycleFiles"))
				return 0;

			char[] mount = new char[Math.Max(path.Length + 2, 260)], volume = new char[64];
			if (!GetVolumePathNameW(path, mount, mount.Length))
				return long.MaxValue;
			string mountPoint = new string(mount).TrimEnd('\0');
			if (GetVolumeNameForVolumeMountPointW(mountPoint, volume, volume.Length)) {
				string id = new string(volume).TrimEnd('\0').TrimEnd('\\');
				using var settings = Registry.CurrentUser.OpenSubKey(Explorer + id[(id.IndexOf('{') is >= 0 and int start ? start : 0)..]);
				if (settings?.GetValue("NukeOnDelete") is 1)
					return 0;
				if (settings?.GetValue("MaxCapacity") is int megabytes)
					return (uint)megabytes * 1024L * 1024L;
			}
			// Not used yet, so there is only the default: a tenth of the first 40 GB and a twentieth of the rest.
			// The margin is for drives that changed their size since.
			if (!GetDiskFreeSpaceExW(mountPoint, out _, out ulong total, out _))
				return long.MaxValue;
			const double Knee = 40.0 * 1024 * 1024 * 1024;
			return (long)(0.9 * (Math.Min(total, Knee) * 0.1 + Math.Max(total - Knee, 0) * 0.05));
		}

		static bool IsSet(RegistryKey hive, string key, string name) {
			using var opened = hive.OpenSubKey(key);
			return opened?.GetValue(name) is int and not 0;
		}

		static void Perform(IReadOnlyList<Request> requests) {
			const uint FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_NOCONFIRMMKDIR = 0x200, FOF_NOERRORUI = 0x400;
			const uint FOFX_RECYCLEONDELETE = 0x80000, FOFX_ADDUNDORECORD = 0x20000000;
			const uint CLSCTX_INPROC_SERVER = 1, CLSCTX_LOCAL_SERVER = 4;

			Marshal.ThrowExceptionForHR(CoCreateInstance(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), IntPtr.Zero,
				CLSCTX_INPROC_SERVER | CLSCTX_LOCAL_SERVER, new Guid(IFileOperation.Iid), out IFileOperation operation));
			var items = new List<IntPtr>();
			try {
				operation.SetOperationFlags(FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOCONFIRMMKDIR | FOF_NOERRORUI | FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD);
				foreach (var request in requests) {
					int created = SHCreateItemFromParsingName(request.Path, IntPtr.Zero, new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), out IntPtr item);
					if (created < 0) {
						request.Result = new(Trash.Status.Failed, Describe(created));
						continue;
					}
					items.Add(item);
					operation.DeleteItem(item, request);
				}
				if (items.Count > 0)
					operation.PerformOperations();
			}
			finally {
				((ComObject)(object)operation).FinalRelease();
				foreach (IntPtr item in items)
					Marshal.Release(item);
			}
		}

		static string Describe(int hresult) => Marshal.GetExceptionForHR(hresult)?.Message ?? $"0x{hresult:X8}";

		/// <summary>One file; the shell reports to it before and after the deletion.</summary>
		[GeneratedComClass]
		sealed partial class Request(string path) : IFileOperationProgressSink {
			public readonly string Path = path;
			/// <summary>Null until the shell has dealt with the file.</summary>
			public Trash.Result? Result;
			public bool Refused;

			public int PreDeleteItem(uint flags, IntPtr item) {
				const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x80;
				const int E_ABORT = unchecked((int)0x80004004);
				// Without this flag the file would be deleted for good. Refusing it stops the whole operation.
				Refused = (flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) == 0;
				return Refused ? E_ABORT : 0;
			}

			public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycledItem) {
				if (!Refused)
					Result = result < 0
						? new(Trash.Status.Failed, Describe(result))
						: new(Trash.Status.Moved, recycledItem == IntPtr.Zero ? "Windows deleted it for good, the recycle bin did not take it" : null);
				return 0;
			}

			public int StartOperations() => 0;
			public int FinishOperations(int result) => 0;
			public int PreRenameItem(uint flags, IntPtr item, IntPtr newName) => 0;
			public int PostRenameItem(uint flags, IntPtr item, IntPtr newName, int result, IntPtr newItem) => 0;
			public int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName) => 0;
			public int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr newItem) => 0;
			public int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName) => 0;
			public int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr newItem) => 0;
			public int PreNewItem(uint flags, IntPtr folder, IntPtr newName) => 0;
			public int PostNewItem(uint flags, IntPtr folder, IntPtr newName, IntPtr templateName, uint attributes, int result, IntPtr newItem) => 0;
			public int UpdateProgress(uint total, uint done) => 0;
			public int ResetTimer() => 0;
			public int PauseTimer() => 0;
			public int ResumeTimer() => 0;
		}

		/// <summary>The unused methods hold the place of the real ones, whose order is fixed; their parameters are left out.</summary>
		[GeneratedComInterface, Guid(Iid)]
		internal partial interface IFileOperation {
			const string Iid = "947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8";

			void Advise();
			void Unadvise();
			void SetOperationFlags(uint flags);
			void SetProgressMessage();
			void SetProgressDialog();
			void SetProperties();
			void SetOwnerWindow();
			void ApplyPropertiesToItem();
			void ApplyPropertiesToItems();
			void RenameItem();
			void RenameItems();
			void MoveItem();
			void MoveItems();
			void CopyItem();
			void CopyItems();
			void DeleteItem(IntPtr item, IFileOperationProgressSink sink);
			void DeleteItems();
			void NewItem();
			[PreserveSig] int PerformOperations();
		}

		[GeneratedComInterface, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
		internal partial interface IFileOperationProgressSink {
			[PreserveSig] int StartOperations();
			[PreserveSig] int FinishOperations(int result);
			[PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr newName);
			[PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr newName, int result, IntPtr newItem);
			[PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName);
			[PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr newItem);
			[PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName);
			[PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr newName, int result, IntPtr newItem);
			[PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
			[PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycledItem);
			[PreserveSig] int PreNewItem(uint flags, IntPtr folder, IntPtr newName);
			[PreserveSig] int PostNewItem(uint flags, IntPtr folder, IntPtr newName, IntPtr templateName, uint attributes, int result, IntPtr newItem);
			[PreserveSig] int UpdateProgress(uint total, uint done);
			[PreserveSig] int ResetTimer();
			[PreserveSig] int PauseTimer();
			[PreserveSig] int ResumeTimer();
		}

		[LibraryImport("ole32.dll")]
		private static partial int CoCreateInstance(in Guid classId, IntPtr outer, uint context, in Guid interfaceId,
			[MarshalUsing(typeof(UniqueComInterfaceMarshaller<IFileOperation>))] out IFileOperation operation);

		[LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
		private static partial int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid interfaceId, out IntPtr item);

		[LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static partial bool GetVolumePathNameW(string path, [Out] char[] mountPoint, int length);

		[LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static partial bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, int length);

		[LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static partial bool GetDiskFreeSpaceExW(string folder, out ulong available, out ulong total, out ulong free);
	}
}
