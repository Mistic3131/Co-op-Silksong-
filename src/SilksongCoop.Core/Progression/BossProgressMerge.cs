using System;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Монотонное объединение прогресса по боссам. Флаг победы и число шёлковых сердец
    /// (<c>PlayerData.silkRegenMax</c>, награда за победу над боссом) могут только расти:
    /// устаревший или повреждённый пакет не должен откатывать уже полученную победу или
    /// награду. Правила вынесены в Core, чтобы тесты проверяли ту же логику, что и мод.
    /// </summary>
    public static class BossProgressMerge
    {
        /// <summary>
        /// Нужно ли применять пришедший по сети флаг победы: имя должно быть в белом
        /// списке <see cref="SharedBossDefeatPolicy"/> и локально флаг ещё не установлен.
        /// </summary>
        public static bool ShouldApplyDefeat(bool localValue, string? name)
            => !localValue && SharedBossDefeatPolicy.IsAllowed(name);

        /// <summary>
        /// Объединяет локальное и удалённое число шёлковых сердец. Удалённое значение
        /// ограничивается сверху <paramref name="maxReasonable"/>; локальное значение
        /// никогда не уменьшается. Возвращает итоговое значение.
        /// </summary>
        public static int MergeSilkHearts(int local, int remote, int maxReasonable)
        {
            int safeLocal = Math.Max(0, local);
            int safeRemote = remote < 0 ? 0 : Math.Min(remote, Math.Max(0, maxReasonable));
            return Math.Max(safeLocal, safeRemote);
        }
    }
}
