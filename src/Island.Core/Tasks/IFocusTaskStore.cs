namespace Island.Core.Tasks;

/// <summary>Persistence of the focus tasks. The board publishes a snapshot only after a successful write.</summary>
public interface IFocusTaskStore
{
    FocusTaskData Load();

    void Save(FocusTaskData data);
}
