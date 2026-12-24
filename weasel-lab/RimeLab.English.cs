using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public partial class RimeLab
{
    // Owned by the same engine thread as the Chinese user dictionary. Only
    // standalone words are persisted. A first sighting never reaches disk.
    private EnglishWords englishWords;

    internal sealed class EnglishWords
    {
        internal const int Capacity = 1024;
        private readonly string path;
        private readonly List<string> pending = new();
        private readonly List<string> words = new();
        private bool dirty;
        private bool writable = true;
        internal string Snapshot { get; private set; } = "";
        internal int Revision { get; private set; }

        internal EnglishWords(string path)
        {
            this.path = path;
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists) return;
                if (file.Length > Capacity * 34 || file.LinkTarget != null) { writable = false; return; }
                foreach (var word in File.ReadLines(path))
                {
                    if (!Valid(word) || words.Count >= Capacity) continue;
                    if (!words.Contains(word, StringComparer.OrdinalIgnoreCase)) words.Add(word);
                }
                Refresh();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { writable = false; }
        }

        private static bool Valid(string word) => word is { Length: >= 2 and <= 32 } && word.All(char.IsAsciiLetter);

        private void Refresh()
        {
            Snapshot = string.Join("\n", words);
            Revision++;
        }

        internal bool Confirm(string word)
        {
            if (!Valid(word)) return false;
            int index = words.FindIndex(w => word.Equals(w, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && words[index] == word)
            {
                Touch(word);
                return false;
            }
            if (!pending.Remove(word))
            {
                if (pending.Count >= 128) pending.RemoveAt(0);
                pending.Add(word);
                return false;
            }
            if (index >= 0) words.RemoveAt(index);
            if (words.Count >= Capacity) words.RemoveAt(0);
            words.Add(word);
            Refresh();
            dirty = true;
            return true;
        }

        internal void Touch(string word)
        {
            int index = words.IndexOf(word);
            if (index < 0 || index == words.Count - 1) return;
            words.RemoveAt(index);
            words.Add(word);
            dirty = true;
        }

        internal bool Forget(string word)
        {
            if (!words.Remove(word)) return false;
            pending.RemoveAll(w => word.Equals(w, StringComparison.OrdinalIgnoreCase));
            Refresh();
            dirty = true;
            return true;
        }

        // New entries and deletions are durable immediately. Ordinary use
        // only changes eviction order, batched until the next save or exit.
        internal bool Save()
        {
            if (!dirty) return true;
            if (!writable) return false;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temporary, words);
                File.Move(temporary, path, true);
                dirty = false;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                return false;
            }
        }
    }

    private void SetEnglishWords()
    {
        if (root.englishWords == null || session == UIntPtr.Zero || CurrentInputScheme != XiaoheSchema) return;
        RimeSetProperty(Session, "ramrempad_english_words", root.englishWords.Snapshot);
        RimeSetProperty(Session, "ramrempad_english_revision", root.englishWords.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private bool PublishEnglishWords()
    {
        root.SetEnglishWords();
        foreach (var child in root.children) child.SetEnglishWords();
        return root.englishWords.Save();
    }

    internal virtual bool ObserveEnglish(string[] explicitWords, string[] accepted)
    {
        if (GetOption("private_mode") || root.englishWords == null) return true;
        bool changed = false;
        foreach (string word in explicitWords.Distinct(StringComparer.Ordinal))
            changed |= root.englishWords.Confirm(word);
        foreach (string word in accepted) root.englishWords.Touch(word);
        return !changed || PublishEnglishWords();
    }

    private bool ForgetEnglish(string word)
    {
        if (root.englishWords == null || !root.englishWords.Forget(word)) return false;
        string spelling = Input();
        bool saved = PublishEnglishWords();
        Clear();
        RestoreSpelling(spelling);
        return saved;
    }
}
