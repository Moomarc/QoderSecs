using System.IO;
using QoderSecs.App.ViewModels;
using QoderSecs.Core.Connection;
using QoderSecs.Core.Profiles;

namespace QoderSecs.App.Tests;

[TestClass]
public sealed class RecordFilterCoordinatorTests
{
    [TestMethod]
    public void FilterAddRemoveAndClear_KeepViewAndHintConsistent()
    {
        var announcements = new List<string>();
        var coordinator = new RecordFilterCoordinator(announcements.Add, _ => Assert.Fail("有效筛选不应报错"));
        var s6f11 = Record(6, 11);
        var s6f12 = Record(6, 12);
        var s2f41 = Record(2, 41);
        coordinator.Add(s6f11);
        coordinator.Add(s6f12);

        coordinator.RecordFilterText = "6f11";
        Assert.IsTrue(coordinator.ApplyRecordFilterCommand.CanExecute(null));
        coordinator.ApplyRecordFilterCommand.Execute(null);

        Assert.IsTrue(coordinator.IsRecordFilterActive);
        Assert.AreEqual("S6F11", coordinator.ActiveRecordFilterText);
        Assert.AreEqual("S6F11", coordinator.RecordFilterText);
        Assert.AreEqual(s6f11, coordinator.RecordsView.Cast<CommunicationRecord>().Single());
        Assert.HasCount(2, coordinator.Records);

        coordinator.Add(s2f41);
        Assert.HasCount(3, coordinator.Records);
        Assert.AreEqual(s6f11, coordinator.RecordsView.Cast<CommunicationRecord>().Single());

        coordinator.Remove(s6f11);
        StringAssert.Contains(coordinator.RecordsHint, "没有 S6F11");
        Assert.IsEmpty(coordinator.RecordsView.Cast<CommunicationRecord>());

        coordinator.ClearRecordFilterCommand.Execute(null);
        Assert.IsFalse(coordinator.IsRecordFilterActive);
        Assert.AreEqual(string.Empty, coordinator.RecordFilterText);
        Assert.AreEqual(2, coordinator.RecordsView.Cast<CommunicationRecord>().Count());
        Assert.HasCount(2, announcements);
    }

    [TestMethod]
    public void InvalidThenEditedText_PreservesPreviousFilterAndClearsErrorState()
    {
        var failures = new List<string>();
        var coordinator = new RecordFilterCoordinator(_ => { }, failures.Add);
        var s6 = Record(6, 11);
        var s2 = Record(2, 41);
        coordinator.Add(s6);
        coordinator.Add(s2);
        coordinator.RecordFilterText = "S6";
        coordinator.ApplyRecordFilterCommand.Execute(null);

        coordinator.RecordFilterText = "not-a-signature";
        Assert.IsFalse(coordinator.RecordFilterHasError);
        coordinator.ApplyRecordFilterCommand.Execute(null);

        Assert.IsTrue(coordinator.RecordFilterHasError);
        Assert.IsTrue(coordinator.IsRecordFilterActive);
        Assert.AreEqual("S6", coordinator.ActiveRecordFilterText);
        Assert.AreEqual(s6, coordinator.RecordsView.Cast<CommunicationRecord>().Single());
        Assert.HasCount(1, failures);

        coordinator.RecordFilterText = "S2";
        Assert.IsFalse(coordinator.RecordFilterHasError);
        Assert.AreEqual("S6", coordinator.ActiveRecordFilterText);
    }

    [TestMethod]
    public void MainViewModel_ForwardsFilterBindingsAndCommands()
    {
        using var owner = new MainViewModel(
            new ConnectionSettingsStore(Path.Combine(AppContext.BaseDirectory, "unused-filter-settings.json")));
        var s6 = Record(6, 11);
        owner.Records.Add(s6);
        owner.Records.Add(Record(2, 41));
        var changedProperties = new List<string?>();
        owner.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        owner.RecordFilterText = "S6F11";
        owner.ApplyRecordFilterCommand.Execute(null);

        Assert.AreEqual("S6F11", owner.RecordFilterText);
        Assert.IsTrue(owner.IsRecordFilterActive);
        Assert.AreEqual(s6, owner.RecordsView.Cast<CommunicationRecord>().Single());
        CollectionAssert.Contains(changedProperties, nameof(MainViewModel.RecordFilterText));
        CollectionAssert.Contains(changedProperties, nameof(MainViewModel.IsRecordFilterActive));
        StringAssert.Contains(owner.StatusMessage, "筛选已开启");
    }

    private static CommunicationRecord Record(int stream, int function) =>
        new(
            SecsDirection.Out,
            stream * 1000 + function,
            new SecsHeader(stream, function, false),
            DateTimeOffset.UnixEpoch,
            null,
            RecordStatus.Sent);
}
