"""Сочетания нагрузок для расчёта каркаса."""


def load_combination(dead: float, live: float, wind: float) -> float:
    """Основное сочетание нагрузок: постоянная + длительная + ветровая с коэффициентом 0,9."""
    return dead + live + 0.9 * wind
