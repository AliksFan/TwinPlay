using System;

namespace TwinPlay
{
    internal sealed class ShortWheelGesture
    {
        private const int Notch = 120;
        private const double BurstGap = .16;
        private double last;
        private int direction, accumulated;
        private bool smooth, fired;

        public void Reset()
        {
            direction = accumulated = 0;
            smooth = fired = false;
        }

        public int Push(int delta, double now)
        {
            int sign = Math.Sign(delta);
            if (sign == 0)
                return 0;
            if (sign != direction || now - last >= BurstGap)
                Reset();
            direction = sign;
            last = now;

            if (!smooth && delta % Notch == 0)
                return delta / Notch;
            smooth = true;
            if (fired)
                return 0;
            accumulated += Math.Abs(delta);
            if (accumulated < Notch)
                return 0;
            fired = true;
            return sign;
        }
    }
}
