using System;
using NightRunnersOnline.Core;
using UnityEngine;

namespace NightRunnersOnline.Game
{
    /// <summary>
    /// Free-flying Drone / Photo Mode camera [F9].
    /// Controls: WASD move, Q/E down/up, Shift fast, Right-click + Mouse rotate, Scroll FOV, F9/ESC exit.
    /// </summary>
    public static class PhotoMode
    {
        public static bool Active { get; private set; }

        private static GameObject _camGo;
        private static Camera _photoCam;
        private static float _yaw;
        private static float _pitch;
        private static float _fov = 58f;
        private static bool _savedCursorVisible;
        private static CursorLockMode _savedCursorLock;

        public static void Toggle()
        {
            if (Active) Exit();
            else Enter();
        }

        public static void Enter()
        {
            if (Active) return;
            var main = LocalCar.MainCam;
            var car = LocalCar.Car;
            if (!LocalCar.Alive(main) && !LocalCar.Alive(car))
            {
                Session.Fail("Enter your car first to use Photo Cam.");
                return;
            }

            try
            {
                _camGo = new GameObject("NRP_PhotoCam");
                UnityEngine.Object.DontDestroyOnLoad(_camGo);
                _photoCam = _camGo.AddComponent<Camera>();

                if (LocalCar.Alive(main))
                {
                    _photoCam.CopyFrom(main);
                    _photoCam.depth = main.depth + 5f;
                    _fov = Mathf.Clamp(main.fieldOfView, 25f, 90f);
                    _camGo.transform.position = main.transform.position + Vector3.up * 0.6f;
                    _camGo.transform.rotation = main.transform.rotation;
                }
                else
                {
                    _photoCam.depth = 20f;
                    _fov = 58f;
                    _camGo.transform.position = car.transform.position - car.transform.forward * 6f + Vector3.up * 2.5f;
                    _camGo.transform.LookAt(car.transform.position + Vector3.up * 0.8f);
                }

                Vector3 e = _camGo.transform.rotation.eulerAngles;
                _yaw = e.y;
                _pitch = Mathf.DeltaAngle(0f, e.x);

                try
                {
                    _savedCursorVisible = Cursor.visible;
                    _savedCursorLock = Cursor.lockState;
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                }
                catch { }

                Active = true;
                Session.Say("Photo Cam ON [F9/ESC to exit]", 3f);
            }
            catch (Exception e)
            {
                Session.Log?.LogWarning("PhotoMode Enter: " + e.Message);
                Exit();
            }
        }

        public static void Exit()
        {
            Active = false;
            try
            {
                if (_camGo != null) UnityEngine.Object.Destroy(_camGo);
            }
            catch { }
            _camGo = null;
            _photoCam = null;
            try
            {
                if (!UI.ModUI.Visible)
                {
                    Cursor.visible = _savedCursorVisible;
                    Cursor.lockState = _savedCursorLock;
                }
            }
            catch { }
        }

        public static void Update()
        {
            if (Input.GetKeyDown(KeyCode.F9) && !UI.ModUI.Visible)
            {
                Toggle();
                return;
            }
            if (!Active) return;

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                Exit();
                return;
            }

            if (!LocalCar.Alive(_camGo) || !LocalCar.Alive(_photoCam))
            {
                Exit();
                return;
            }

            float dt = Time.unscaledDeltaTime;

            // Right-mouse drag rotates camera freely
            if (Input.GetMouseButton(1))
            {
                float mx = Input.GetAxisRaw("Mouse X");
                float my = Input.GetAxisRaw("Mouse Y");
                _yaw += mx * 3.0f;
                _pitch = Mathf.Clamp(_pitch - my * 3.0f, -80f, 80f);
            }
            _camGo.transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);

            float speed = Input.GetKey(KeyCode.LeftShift) ? 38f : 12f;
            Vector3 move = Vector3.zero;
            if (Input.GetKey(KeyCode.W)) move += _camGo.transform.forward;
            if (Input.GetKey(KeyCode.S)) move -= _camGo.transform.forward;
            if (Input.GetKey(KeyCode.D)) move += _camGo.transform.right;
            if (Input.GetKey(KeyCode.A)) move -= _camGo.transform.right;
            if (Input.GetKey(KeyCode.E) || Input.GetKey(KeyCode.Space)) move += Vector3.up;
            if (Input.GetKey(KeyCode.Q) || Input.GetKey(KeyCode.LeftControl)) move -= Vector3.up;
            if (move.sqrMagnitude > 0.001f)
                _camGo.transform.position += move.normalized * (speed * dt);

            float scroll = Input.GetAxis("Mouse ScrollWheel");
            if (Mathf.Abs(scroll) > 0.001f)
            {
                _fov = Mathf.Clamp(_fov - scroll * 28f, 22f, 92f);
                _photoCam.fieldOfView = _fov;
            }
        }
    }
}
