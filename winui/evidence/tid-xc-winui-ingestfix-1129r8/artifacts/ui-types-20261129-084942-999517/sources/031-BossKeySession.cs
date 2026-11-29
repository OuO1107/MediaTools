#nullable enable

using System;
using System.Threading.Tasks;

namespace MediaTools.Windows.BossKey
{
    // 注入点仅用于隔离验证；生产实现只拥有握手授权的一个主窗口。
    public interface IBossKeyPlatform
    {
        bool IsVisible { get; }
        bool Register(int id, BossKeyChord chord, out int error);
        bool Unregister(int id, out int error);
        bool Hide(out int error, out string detail);
        bool Restore(out int error, out string detail);
    }

    // 迟到录制回执必须仍属于同一次导航；离开再返回也不能继承旧录制。
    public sealed class BossKeyRecordingGuard
    {
        public long Generation { get; private set; }
        public bool Visible { get; private set; }
        public void Navigate(bool visible) { Generation = unchecked(Generation + 1); Visible = visible; }
        public bool CanComplete(long generation) => Visible && Generation == generation;
    }

    public static class BossKeyStartup
    {
        // 同时等连接与进程退出，不把早退、身份拒绝拖到握手超时后才报。
        public static async Task AwaitConnectionAsync(Task connection, Task<int> exited)
        {
            Task first = await Task.WhenAny(connection, exited).ConfigureAwait(false);
            if (first == exited) throw new BossKeyAgentExitException(await exited.ConfigureAwait(false));
            await connection.ConfigureAwait(false);
        }
    }

    public sealed class BossKeySession
    {
        private readonly IBossKeyPlatform _platform;
        private int _registration = 1;
        private int _error;
        private string _detail = "尚未注册热键。";
        private bool _ok = true;
        private bool _resumeRegistered;
        public BossKeyChord Chord { get; private set; } = BossKeyChord.Default;
        public bool Registered { get; private set; }
        public bool Suspended { get; private set; }

        public BossKeySession(IBossKeyPlatform platform) => _platform = platform;

        public BossKeyPacket Status(int id) => new() {
            Id = id, Kind = "status", Modifiers = Chord.Modifiers, Key = Chord.Key,
            Registered = Registered, Suspended = Suspended, Hidden = !_platform.IsVisible,
            Ok = _ok, Error = _error, Detail = _detail
        };

        private void Result(bool ok, int error, string detail)
        {
            _ok = ok; _error = error; _detail = detail;
        }

        public void Apply(BossKeyChord chord)
        {
            if (!chord.IsValid) { Result(false, 87, "热键无效。F12为系统保留键；单键只允许功能键。"); return; }
            if (Registered && chord == Chord) { Result(true, 0, "热键已注册。 "); return; }
            int next = _registration == 1 ? 2 : 1;
            if (!_platform.Register(next, chord, out int error))
            {
                Result(false, error, "热键注册失败，可能被占用；原热键未改变。");
                return;
            }
            // 先拿到新键，再放旧键；失败回滚新键，绝不把断开的注册报成成功。
            if (Registered && !_platform.Unregister(_registration, out error))
            {
                if (!_platform.Unregister(next, out int rollbackError))
                    throw new InvalidOperationException($"释放热键失败（{error}），回滚也失败（{rollbackError}），退出清理。");
                Result(false, error, "释放旧热键失败，已撤回新注册。");
                return;
            }
            _registration = next; Chord = chord; Registered = true; Suspended = false;
            Result(true, 0, "热键已注册；按一次藏好，再按一次回来。");
        }

        public void Suspend()
        {
            if (Suspended) { Result(true, 0, "热键已经暂停。"); return; }
            bool wasRegistered = Registered;
            if (Registered && !_platform.Unregister(_registration, out int error))
            { Result(false, error, "无法暂停热键，未进入录制。"); return; }
            _resumeRegistered = wasRegistered;
            Registered = false; Suspended = true;
            Result(true, 0, "录制期间热键已暂停；取消或离页时恢复。");
        }

        public void Resume()
        {
            if (!Suspended) { Result(true, 0, Registered ? "热键保持注册。" : "此前未注册，仍未布防。"); return; }
            if (!_resumeRegistered)
            {
                Suspended = false;
                Result(true, 0, "录制已结束；此前未注册，仍未布防。");
                return;
            }
            Apply(Chord);
        }

        public void Toggle(int id)
        {
            if (!Registered || Suspended || id != _registration) return;
            bool ok;
            int error;
            string detail;
            if (_platform.IsVisible) ok = _platform.Hide(out error, out detail);
            else ok = _platform.Restore(out error, out detail);
            Result(ok, error, detail);
        }

        public void Restore()
        {
            bool ok = _platform.Restore(out int error, out string detail);
            Result(ok, error, detail);
        }

        public void Close()
        {
            Restore();
            if (Registered && !_platform.Unregister(_registration, out int error))
            { Result(false, error, "窗口已请求恢复，但热键释放失败，进程将退出。"); return; }
            Registered = false; Suspended = false;
        }
    }
}
