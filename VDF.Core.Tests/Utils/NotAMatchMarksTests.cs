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

using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

public class NotAMatchMarksTests {
	static List<HashSet<string>> Marks(params string[] marks) => marks.Select(mark => mark.Split(' ').ToHashSet(PathComparer.ForCurrentPlatform)).ToList();

	[Fact]
	public void FilesDiffer_WhenOneMarkNamesBoth() {
		var marks = new NotAMatchMarks(Marks("a b", "x c", "b c d", "y a"));

		Assert.True(marks.Differ("a", "b"));
		Assert.True(marks.Differ("b", "d"));
		Assert.True(marks.Differ("d", "b"));
		Assert.False(marks.Differ("a", "c")); // both differ from b, which says nothing about them
		Assert.False(marks.Differ("a", "unknown"));
		Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), marks.Differ("A", "B"));
	}

	[Theory]
	[InlineData("a b c", true)]
	[InlineData("a b", true)]
	[InlineData("b c d", true)] // b c, b d and c d by one mark each
	[InlineData("a b c d", false)] // nothing about a and d
	[InlineData("a b new", false)]
	[InlineData("new", false)]
	public void AllDiffer_AlsoWhenSeveralMarksSaySoTogether(string group, bool expected) =>
		Assert.Equal(expected, new NotAMatchMarks(Marks("a b c", "b d", "d c")).AllDiffer(group.Split(' ')));

	[Fact]
	public void LaterChanges_DoNotReachAScanThatRuns() {
		var list = Marks("a b", "c d");
		var marks = new NotAMatchMarks(list);

		list.AddRange(Marks("e f"));
		list[0].Clear();
		list.RemoveAt(1);

		Assert.True(marks.Differ("a", "b") && marks.Differ("c", "d"));
		Assert.False(marks.Differ("e", "f"));
	}

	[Fact]
	public void MarkedFiles_AreThoseWithTheOtherOneInTheirGroup() {
		Guid one = Guid.NewGuid(), two = Guid.NewGuid();
		(Guid Group, string Path)[] files = [(one, "a"), (one, "new"), (one, "b"), (two, "c"), (two, "other"), (one, "e"), (two, "f")];

		var marked = new NotAMatchMarks(Marks("a b c", "e f")).FindMarked(files, f => f.Group, f => f.Path);

		Assert.Equal(["a", "b"], marked.Select(f => f.Path).Order());
	}
}
