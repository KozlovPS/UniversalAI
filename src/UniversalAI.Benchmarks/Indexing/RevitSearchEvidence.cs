namespace UniversalAI.Benchmarks.Indexing;

/// <summary>Source coordinates make the same relevance judgments portable across chunk boundaries.</summary>
internal static class RevitSearchEvidence
{
    internal sealed record Span(string Title, int Start, int End)
    {
        public bool Touches(IndexChunk chunk) => chunk.Title == Title && Start < chunk.End && chunk.Start < End;
        public bool Covered(IEnumerable<IndexChunk> chunks)
        {
            int cursor = Start;
            foreach (var chunk in chunks.Where(Touches).OrderBy(c => c.Start))
            {
                if (chunk.Start > cursor) return false;
                cursor = Math.Max(cursor, chunk.End);
                if (cursor >= End) return true;
            }
            return false;
        }
    }

    // One alternative per accepted day-22 section. All quotes in an alternative are required.
    public static Span[][] For(Day22RagBenchmark.Probe probe)
    {
        string[][] quotes = probe.Id switch
        {
            "Q01" => [["высота стены только на панели просмотра", "Высота образца не влияет на высоту стен данного типа в проекте"]],
            "Q02" => [["правой кнопкой мыши и выберите \"Разбить\"", "Инструмент для их повторной сборки не предусмотрен"]],
            "Q03" => [["Положительный угол скоса перемещает торец навстречу стене", "Для врезанных профилей положительный угол скоса перемещает торец от стены"]],
            "Q04" => [["При изменении размеров стены-основы размеры ведомых стен (как и размеры окон и дверей) не изменяются",
                "При перемещении стены-основы ведомая стена перемещается вместе с ней"]],
            "Q05" => [["Это значение равно 1 для первой размещаемой двери, и оно увеличивается на 1 для каждой последующей двери, вне зависимости от типа"],
                ["для первой размещаемой в проекте двери параметру \"Марка\" по умолчанию будет присвоено значение 1",
                "Для следующей размещаемой двери, независимо от типа, значение параметра \"Марка\" равно 2"]],
            "Q06" => [["Чтобы удалить дверь навесной стены, выберите ее и снова замените ее на панель навесной стены с помощью списка выбора типа"]],
            "Q07" => [["изменения стороны навески (ориентации по горизонтали) или направления открывания (ориентации по вертикали)",
                "для семейств дверей, созданных с элементами управления ориентацией по горизонтали",
                "для семейств дверей, созданных с элементами управления ориентацией по вертикали"]],
            "Q08" => [["отображения значения свойства \"Маркировка типоразмера\" для окна",
                "Марка окна не отображается, если какая-либо часть маркированного окна находится вне области подрезки аннотации"]],
            "Q09" => [["Эти значения не зависят от регистра, а символ подчеркивания можно опускать"]],
            "Q10" => [["Glass Pane Material | Материал оконного стекла", "Sash Material | Материал оконного переплета"]],
            _ => throw new ArgumentOutOfRangeException(nameof(probe))
        };
        if (quotes.Length != probe.GoldIds.Length) throw new InvalidDataException(probe.Id);
        return quotes.Select((group, i) =>
        {
            var source = RevitManualIndex.Saved.Value.Get(probe.GoldIds[i]);
            return group.Select(quote =>
            {
                int offset = source.Text.IndexOf(quote, StringComparison.Ordinal);
                if (offset < 0 || offset != source.Text.LastIndexOf(quote, StringComparison.Ordinal))
                    throw new InvalidDataException($"Неоднозначная разметка {probe.Id} в {source.ChunkId}: {quote}");
                return new Span(source.Title, source.Start + offset, source.Start + offset + quote.Length);
            }).ToArray();
        }).ToArray();
    }
}
