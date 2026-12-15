using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class SyncSettings
    {
        /// <summary>科目 → 课件文件夹。设置页里可以直接增删改。</summary>
        // ---- 控制面板窗口几何（2026-10-24 老师要求"跟正常软件一样"）----
        // 0 = 没有记录过：宽度/高度 < 480/360 时用 axaml 里的默认值，坐标 0,0 视为"没记录"。
        int panelWidth, panelHeight, panelLeft, panelTop;

        public int PanelWidth
        {
            get { return panelWidth; }
            set { Set(ref panelWidth, value); }
        }

        public int PanelHeight
        {
            get { return panelHeight; }
            set { Set(ref panelHeight, value); }
        }

        public int PanelLeft
        {
            get { return panelLeft; }
            set { Set(ref panelLeft, value); }
        }

        public int PanelTop
        {
            get { return panelTop; }
            set { Set(ref panelTop, value); }
        }

        public ObservableCollection<SubjectFolder> SubjectFolders
        {
            get { return subjectFolders; }
            set
            {
                if (value == null || ReferenceEquals(value, subjectFolders)) return;
                // 旧集合里的每一行也要逐个解订阅：它们当初在 OnFoldersChanged / 构造里挂上了
                // OnFolderChanged。只解集合事件的话，被换掉的那些 SubjectFolder 会一直活着
                // （设置页每次重新加载都漏一批），而且它们改一个字段仍会往**新**设置对象上
                // 抛 PropertyChanged(SubjectFolders)，宿主会把一份早就没人看的配置存回去。
                subjectFolders.CollectionChanged -= OnFoldersChanged;
                foreach (SubjectFolder old in subjectFolders) Hook(old, false);
                subjectFolders = value;
                subjectFolders.CollectionChanged += OnFoldersChanged;
                foreach (SubjectFolder f in subjectFolders) Hook(f, true);
                Raise(nameof(SubjectFolders));
            }
        }

        /// <summary>
        /// 科目 → 药丸进度条颜色（2026-10-25 用户第 9 条："每科改颜色，设置可以调每科对应的颜色"）。
        /// 集合为空时用内置的 <see cref="DefaultColorSubjects"/>/<see cref="DefaultColorHexes"/> 兜底，
        /// 表里没有的科目回退成主题强调色（见 CardAppearance 里的配色查询）。
        /// </summary>
        public ObservableCollection<SubjectColor> SubjectColors
        {
            get { return subjectColors; }
            set
            {
                if (value == null || ReferenceEquals(value, subjectColors)) return;
                // 换集合时逐行解订阅，理由同 SubjectFolders：被换掉的行不能继续往新对象上抛事件。
                subjectColors.CollectionChanged -= OnSubjectColorsChanged;
                foreach (SubjectColor old in subjectColors) HookColor(old, false);
                subjectColors = value;
                subjectColors.CollectionChanged += OnSubjectColorsChanged;
                foreach (SubjectColor c in subjectColors) HookColor(c, true);
                Raise(nameof(SubjectColors));
            }
        }

    }
}
