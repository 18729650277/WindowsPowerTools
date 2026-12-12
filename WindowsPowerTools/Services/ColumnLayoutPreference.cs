using System.Collections.Generic;

namespace WindowsPowerTools.Services
{
    /// <summary>单列偏好：列标识与宽度。</summary>
    public sealed class ColumnPreference
    {
        public string Key { get; set; } = string.Empty;

        public double Width { get; set; }
    }

    /// <summary>某个列表的列布局偏好：列顺序、宽度、排序状态。</summary>
    public sealed class ColumnLayoutPreference
    {
        public List<ColumnPreference> Columns { get; set; } = new();

        /// <summary>排序用的列 Key；空表示不排序。</summary>
        public string SortKey { get; set; } = string.Empty;

        public bool SortDescending { get; set; }
    }
}
