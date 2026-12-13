-- Отчёт по расходу материалов за месяц
SELECT material_name, SUM(quantity) AS total
FROM material_usage
WHERE month = '2026-03'
GROUP BY material_name;
