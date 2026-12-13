using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using OmegaSolver.Core;
using Xunit;

namespace OmegaSolver.Tests;

public class JournalUndoTests
{
    [Fact]
    public void UndoRestoresOriginalValueInReverseOrderAndRemovesNewValue()
    {
        string subKey = $@"Software\OmegaSolver.JournalUndo.Tests-{Guid.NewGuid():N}";
        string registryPath = @"HKEY_CURRENT_USER\" + subKey;
        string file = Path.GetTempFileName();
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKey);
            key.SetValue("existing", 42, RegistryValueKind.DWord);
            key.SetValue("untouched", "keep", RegistryValueKind.String);

            var journal = Journal.Start("undo-test");
            journal.RecordRegistry(registryPath, "existing", 7, RegistryValueKind.DWord, "first change");
            key.SetValue("existing", 7, RegistryValueKind.DWord);
            journal.RecordRegistry(registryPath, "existing", 9, RegistryValueKind.DWord, "second change");
            key.SetValue("existing", 9, RegistryValueKind.DWord);
            journal.RecordRegistry(registryPath, "new", "remove", RegistryValueKind.String, "create value");
            key.SetValue("new", "remove", RegistryValueKind.String);

            File.WriteAllText(file, JsonSerializer.Serialize(journal));

            Assert.True(Journal.Undo(file, out string message), message);
            Assert.Equal(RegistryValueKind.DWord, key.GetValueKind("existing"));
            Assert.Equal(42, Assert.IsType<int>(key.GetValue("existing")));
            Assert.Null(key.GetValue("new"));
            Assert.Equal("keep", key.GetValue("untouched"));
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false); }
            finally { File.Delete(file); }
        }
    }

    [Fact]
    public void UndoReturnsFalseForJournalWithoutReversibleChanges()
    {
        string file = Path.GetTempFileName();
        try
        {
            var journal = Journal.Start("undo-test");
            journal.RecordNote("cleanup", "No reversible change");
            File.WriteAllText(file, JsonSerializer.Serialize(journal));

            Assert.False(Journal.Undo(file, out string message));
            Assert.Equal("Este diario no contiene cambios reversibles.", message);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
