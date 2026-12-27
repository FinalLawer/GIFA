namespace Gifa.Bearing;

// Render-only state; never fed back into either recognition tracker.
internal sealed class BearingTween
{
    private const double SettledDegrees = .25;
    private BearingReading? target;
    internal BearingReading? Shown { get; private set; }
    internal bool Moving => Shown?.Degrees != target?.Degrees;

    internal void SetTarget(BearingReading? reading, bool animate)
    {
        target = reading;
        if (!animate || reading is not { } next || Shown is not { } prior ||
            Math.Abs(BearingAngles.Difference(next.Degrees, prior.Degrees)) is <= SettledDegrees or > 90)
            Shown = reading;
        else
            Shown = next with { Degrees = prior.Degrees };
    }

    internal void Advance(double fraction)
    {
        if (!Moving || Shown is not { } prior || target is not { } next) return;
        var delta = BearingAngles.Difference(next.Degrees, prior.Degrees);
        Shown = Math.Abs(delta * (1 - fraction)) <= SettledDegrees ? next :
            next with { Degrees = BearingAngles.Wrap(prior.Degrees + delta * fraction) };
    }
}

internal sealed class ArrowTracker
{
    private double? angle;
    private double speed;
    private long updated;
    private double? pending;
    private BearingReading? displayed;
    private long lastSeen;

    internal void Reset() => (angle, speed, updated, pending, displayed, lastSeen) = (null, 0, 0, null, null, 0);

    internal BearingReading? Observe(BearingReading? observation, long now)
    {
        if (observation is not { } reading)
        {
            (angle, speed, pending) = (null, 0, null);
            return now - lastSeen < 1000 ? displayed : displayed = null;
        }
        if (angle is not { } previous) return Accept(reading, now);
        var dt = Math.Clamp((now - updated) / 1000d, .008, .4);
        var predicted = BearingAngles.Wrap(previous + speed * dt);
        var error = BearingAngles.Difference(reading.Degrees, predicted);
        if (Math.Abs(error) > 130)
        {
            if (pending is { } candidate && reading.Confidence >= .5 &&
                Math.Abs(BearingAngles.Difference(reading.Degrees, candidate)) < 30) return Accept(reading, now);
            pending = reading.Degrees;
            updated = lastSeen = now;
            return displayed;
        }
        pending = null;
        var value = BearingAngles.Wrap(predicted + (.32 + .30 * reading.Confidence) * error);
        speed = Math.Clamp(speed + (.06 + .10 * reading.Confidence) * error / dt, -540, 540);
        angle = value;
        updated = lastSeen = now;
        return displayed = reading with { Degrees = value };
    }

    private BearingReading Accept(BearingReading reading, long now)
    {
        (angle, speed, updated, pending, displayed, lastSeen) = (reading.Degrees, 0, now, null, reading, now);
        return reading;
    }
}

internal sealed class ViewTracker
{
    private double? angle;
    private double? pending;
    private double confidence;
    private long updated;

    internal void Reset() => (angle, pending, confidence, updated) = (null, null, 0, 0);

    internal BearingReading? Observe(BearingReading? observation, long now, bool mapPresent)
    {
        if (!mapPresent) { Reset(); return null; }
        if (observation is not { Confidence: > .12 } reading)
        {
            if (angle is not { } held || now - updated > 1200) { Reset(); return null; }
            confidence *= .85;
            return new(held, confidence);
        }
        if (pending is { } candidate)
        {
            pending = null;
            if (Math.Abs(BearingAngles.Difference(reading.Degrees, candidate)) < 30) angle = reading.Degrees;
        }
        updated = now;
        confidence = reading.Confidence;
        if (angle is not { } previous) angle = reading.Degrees;
        else
        {
            var delta = BearingAngles.Difference(reading.Degrees, previous);
            if (Math.Abs(delta) > 100) pending = reading.Degrees;
            else angle = BearingAngles.Wrap(previous + (.10 + .62 * confidence) * delta);
        }
        return new(angle.Value, confidence);
    }
}
