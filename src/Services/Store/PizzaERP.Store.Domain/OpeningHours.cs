namespace PizzaERP.Store.Domain;

// Intervals are local to the branch timezone; overnight intervals end on the next day.
public sealed record OpeningHours(DayOfWeek Day, TimeOnly Opens, TimeOnly Closes)
{
    public bool Contains(DateTime local)
    {
        var time = TimeOnly.FromDateTime(local);
        return Opens < Closes
            ? local.DayOfWeek == Day && time >= Opens && time < Closes
            : (local.DayOfWeek == Day && time >= Opens)
              || (local.DayOfWeek == (DayOfWeek)(((int)Day + 1) % 7) && time < Closes);
    }

    public void Validate()
    {
        if (!Enum.IsDefined(Day) || Opens == Closes)
            throw new ArgumentException("Hours require a valid day and different opening/closing times.");
    }
}
