using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AppAudioClipper.Core.Models;
using AppAudioClipper.Core.Services;

namespace AppAudioClipper.ViewModels;

/// <summary>Delete, rename, trim, split and merge in the review list, all undoable.</summary>
public partial class MainViewModel
{
    private readonly Stack<Action> _undo = new();

    public bool CanUndo => _undo.Count > 0;

    private void PushUndo(Action revert)
    {
        _undo.Push(revert);
        OnPropertyChanged(nameof(CanUndo));
    }

    private void ClearUndo()
    {
        _undo.Clear();
        OnPropertyChanged(nameof(CanUndo));
    }

    [RelayCommand]
    public void Undo()
    {
        if (!IsReviewing || IsExporting || _undo.Count == 0) return;
        _undo.Pop()();
        OnPropertyChanged(nameof(CanUndo));
        StatusMessage = "Undone.";
    }

    /// <summary>Takes <paramref name="remove"/> out of the list and puts <paramref name="add"/> at <paramref name="index"/>.</summary>
    private void Swap(int index, IReadOnlyList<CapturedClipViewModel> remove, IReadOnlyList<CapturedClipViewModel> add)
    {
        foreach (var clip in remove)
        {
            clip.Release();
            SetDeletedMarker(clip.TempFilePath, true);
            Clips.Remove(clip);
        }

        index = Math.Clamp(index, 0, Clips.Count);
        foreach (var clip in add)
        {
            SetDeletedMarker(clip.TempFilePath, false);
            Clips.Insert(index++, clip);
        }

        ClipCount = Clips.Count;
        UpdateSessionTotals();

        // The editor follows what changed: the new or restored clip, else the neighbour of a deleted one
        if (add.Count > 0) SelectedClip = add[0];
        else if (SelectedClip != null && remove.Contains(SelectedClip))
            SelectedClip = Clips.Count == 0 ? null : Clips[Math.Min(index, Clips.Count - 1)];
    }

    private void Replace(int index, IReadOnlyList<CapturedClipViewModel> remove, IReadOnlyList<CapturedClipViewModel> add)
    {
        Swap(index, remove, add);
        PushUndo(() => Swap(index, add, remove));
    }

    private static void SetDeletedMarker(string clipPath, bool deleted)
    {
        try
        {
            string marker = ClipRecovery.DeletedMarkerPath(clipPath);
            if (deleted) File.WriteAllText(marker, string.Empty);
            else File.Delete(marker);
        }
        catch (Exception ex)
        {
            App.Log($"Could not update delete marker for '{clipPath}': {ex.Message}");
        }
    }

    private void DeleteClip(CapturedClipViewModel clip)
    {
        if (IsExporting)
        {
            StatusMessage = "Wait for the export to finish before deleting clips.";
            return;
        }

        int index = Clips.IndexOf(clip);
        if (index < 0) return;
        Replace(index, new[] { clip }, Array.Empty<CapturedClipViewModel>());
        StatusMessage = $"Deleted {clip.CustomName}. Press Ctrl+Z to undo.";
    }

    private void EditClip(CapturedClipViewModel clip, ClipEdit edit)
    {
        int index = Clips.IndexOf(clip);
        if (index < 0 || IsExporting || IsSessionActive) return;

        long cursor = (long)(clip.CursorFraction * clip.DurationMs);
        const long minPiece = CapturedClipViewModel.MinPieceMs;
        if (edit is ClipEdit.TrimStart or ClipEdit.TrimEnd or ClipEdit.Split &&
            (cursor < minPiece || cursor > clip.DurationMs - minPiece))
        {
            StatusMessage = "Click the clip's waveform first to choose where to cut.";
            return;
        }
        var (from, to) = clip.TrimRange;
        if (edit == ClipEdit.TrimToRange && (to - from < minPiece || (from <= 0 && to >= clip.DurationMs)))
        {
            StatusMessage = "Move a trim handle first to choose what to keep.";
            return;
        }
        if (edit == ClipEdit.MergeWithNext && index == Clips.Count - 1)
        {
            StatusMessage = "There is no clip after this one to merge with.";
            return;
        }

        clip.Release();
        var created = new List<string>();
        try
        {
            string source = clip.TempFilePath;
            var remove = new List<CapturedClipViewModel> { clip };
            var add = new List<CapturedClipViewModel>();

            CapturedClipViewModel Cut(long from, long to, string name)
            {
                string path = WavEdit.NextEditPath(source);
                created.Add(path);
                WavEdit.Extract(source, path, from, to);
                return LoadEdited(path, clip, name);
            }

            switch (edit)
            {
                case ClipEdit.TrimStart:
                    add.Add(Cut(cursor, clip.DurationMs + 1, clip.CustomName));
                    break;
                case ClipEdit.TrimEnd:
                    add.Add(Cut(0, cursor, clip.CustomName));
                    break;
                case ClipEdit.TrimToRange:
                    add.Add(Cut(from, to, clip.CustomName));
                    break;
                case ClipEdit.Split:
                    add.Add(Cut(0, cursor, $"{clip.CustomName} (1)"));
                    add.Add(Cut(cursor, clip.DurationMs + 1, $"{clip.CustomName} (2)"));
                    break;
                case ClipEdit.MergeWithNext:
                    var next = Clips[index + 1];
                    next.Release();
                    remove.Add(next);
                    string merged = WavEdit.NextEditPath(source);
                    created.Add(merged);
                    WavEdit.Concat(new[] { source, next.TempFilePath }, merged);
                    add.Add(LoadEdited(merged, clip, clip.CustomName));
                    break;
            }

            Replace(index, remove, add);
            StatusMessage = "Clip edited. Press Ctrl+Z to undo.";
        }
        catch (Exception ex)
        {
            foreach (var path in created)
            {
                try { File.Delete(path); } catch { }
            }
            Alert($"That edit didn't work: {ex.Message}", ex);
        }
    }

    private CapturedClipViewModel LoadEdited(string path, CapturedClipViewModel original, string name)
    {
        CapturedClip clip = ClipRecovery.TryLoadClip(path)
            ?? throw new InvalidOperationException("The edited clip contains no audio.");
        clip.DefaultName = original.DefaultName;
        clip.CustomName = name;
        clip.TrackName = original.Model.TrackName;
        clip.SelectedForExport = original.SelectedForExport;
        try { File.WriteAllText(Path.ChangeExtension(path, ".name"), name); } catch { }
        return CreateClipViewModel(clip);
    }

    [RelayCommand]
    public void ApplyPrefix()
    {
        if (string.IsNullOrWhiteSpace(PrefixText)) return;

        // "VO_Line_" -> VO_Line_001, "VO_Line" -> VO_Line_001
        string prefix = PrefixText.Trim();
        string separator = prefix.EndsWith('_') || prefix.EndsWith('-') ? string.Empty : "_";

        var targets = Clips.Where(c => c.SelectedForExport).ToList();
        if (targets.Count == 0) return;

        var oldNames = targets.Select(c => c.CustomName).ToList();
        for (int i = 0; i < targets.Count; i++)
        {
            targets[i].CustomName = $"{prefix}{separator}{i + 1:D3}";
        }
        PushUndo(() =>
        {
            for (int i = 0; i < targets.Count; i++) targets[i].CustomName = oldNames[i];
        });
        StatusMessage = $"Applied prefix '{prefix}' to {targets.Count} clips. Press Ctrl+Z to undo.";
    }
}
