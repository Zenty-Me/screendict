using System;

namespace ScreenDict.Core
{
    /// <summary>
    /// SM-2 scheduling shared by the review preview and the persisted grade, so the card
    /// shown before rating matches exactly what is written afterwards.
    /// </summary>
    public static class ReviewSchedule
    {
        public static VocabItem Preview(VocabItem before, int q, DateTime now)
        {
            if (before == null) throw new ArgumentNullException("before");
            if (q != 1 && q != 3 && q != 5)
                throw new ArgumentOutOfRangeException("q", q, "Grade must be 1, 3 or 5.");

            var clone = VocabClone.Clone(before);
            var oldEf = clone.Ease;

            if (q < 3)
            {
                clone.Interval = 1;
                clone.Reps = 0;
                clone.Lapses++;
            }
            else
            {
                clone.Interval = clone.Reps == 0
                    ? 1
                    : (clone.Reps == 1 ? 6 : (int)Math.Floor(clone.Interval * oldEf + 0.5));
                clone.Reps++;
            }

            clone.Ease = Math.Max(1.3, oldEf + 0.1 - (5 - q) * (0.08 + (5 - q) * 0.02));
            clone.Due = now.ToUniversalTime().AddDays(clone.Interval);
            clone.HasBeenGraded = true;
            return clone;
        }
    }
}