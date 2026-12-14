using Shared.Sync;
using State = Shared.Sync.MovePlacerRules.MovableState;

static class GameplayFixTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("move placer: finished when every movable is delivered or gone", PlacerFinished),
        ("move placer: still pending while any movable is elsewhere or carried", PlacerPending),
    };

    static void PlacerFinished()
    {
        Check.Equal(true, MovePlacerRules.IsFinished(null));
        Check.Equal(true, MovePlacerRules.IsFinished(new State[0]));
        Check.Equal(true, MovePlacerRules.IsFinished(new[] { State.Gone }));
        Check.Equal(true, MovePlacerRules.IsFinished(new[] { State.LooseOnPlacerCell, State.Gone }));
    }

    static void PlacerPending()
    {
        Check.Equal(false, MovePlacerRules.IsFinished(new[] { State.Pending }));
        Check.Equal(false, MovePlacerRules.IsFinished(new[] { State.LooseOnPlacerCell, State.Pending, State.Gone }));
    }
}
