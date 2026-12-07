namespace Engine;

public sealed class FixedStepLoop
{
    public const double Step = 1.0 / 60.0;
    private double _acc;
    public long Tick { get; private set; }

    public void Advance(double dt, Action<double> update)
    {
        _acc += Math.Min(dt, 0.25);
        while (_acc >= Step)
        {
            update(Step);
            _acc -= Step;
            Tick++;
        }
    }
}