using System;

namespace Calc
{
    /// <summary>Расчёт массы арматуры для фундаментной плиты.</summary>
    public static class RebarCalculator
    {
        // Масса одного погонного метра стержня d16 по ГОСТ 34028-2016, кг
        private const double MassPerMeterD16 = 1.578;

        /// <summary>Расчёт массы арматуры: длина стержней в метрах умножается на массу погонного метра.</summary>
        public static double CalculateRebarMass(double totalLengthMeters)
        {
            if (totalLengthMeters < 0) throw new ArgumentOutOfRangeException(nameof(totalLengthMeters));
            return totalLengthMeters * MassPerMeterD16;
        }
    }
}
