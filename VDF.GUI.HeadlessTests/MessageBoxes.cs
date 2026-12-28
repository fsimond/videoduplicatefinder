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

using Avalonia.Controls;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>Plays the user who answers the message boxes of the main window.</summary>
static class MessageBoxes {
	/// <summary>
	/// Waits for a command to end and answers its message boxes in order; there have to be exactly as many.
	/// </summary>
	/// <param name="answers">Null closes a box without an answer.</param>
	/// <returns>The text of each box, with the name of the button in front that Enter would press.</returns>
	public static async Task<string[]> Answer(Task command, params MessageBoxButtons?[] answers) {
		var (window, _) = HeadlessUi.Shell();
		var texts = new List<string>();
		while (!command.IsCompleted) {
			HeadlessUi.Pump();
			if (window.OwnedWindows.OfType<MessageBoxView>().FirstOrDefault() is { } box) {
				string? button = (box.FocusManager?.GetFocusedElement() as Button)?.Name;
				texts.Add($"[{button}] {((MessageBoxVM)box.DataContext!).Message}");
				box.Close(texts.Count <= answers.Length ? answers[texts.Count - 1] : null);
				HeadlessUi.Pump();
			}
			await Task.Delay(5);
		}
		await command;
		Assert.True(texts.Count == answers.Length, $"{answers.Length} question(s) expected, got:\n{string.Join("\n---\n", texts)}");
		return texts.ToArray();
	}
}
