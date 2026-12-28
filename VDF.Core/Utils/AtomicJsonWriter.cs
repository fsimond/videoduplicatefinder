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

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace VDF.Core.Utils {
	/// <summary>Writes JSON to a file so that a crash cannot leave a part of it, see <see cref="AtomicFile"/>.</summary>
	public static class AtomicJsonWriter {
		// Only the JsonTypeInfo overload exists: the JsonSerializerOptions-based one
		// carried RequiresUnreferencedCode and was unused.
		public static void Write<T>(string path, T value, JsonTypeInfo<T> typeInfo) =>
			AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

		public static async Task WriteAsync<T>(string path, T value, JsonTypeInfo<T> typeInfo, CancellationToken ct = default) {
			byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo); // before the caller goes on and changes the value
			await Task.Run(() => AtomicFile.Write(path, json), ct);
		}
	}
}
