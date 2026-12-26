using UnityEngine;

// Звук езды: шум воды на горке, ветер от скорости, удар и вибрация при посадке.
// Источники звука лежат на объекте сцены (меню Water Slides/Setup Ride Audio).
public class RideAudio : MonoBehaviour
{
    [Tooltip("Игрок. Пусто — находится в сцене сам.")]
    [SerializeField] PlayerView _player;
    [Tooltip("Источник зацикленного шума воды.")]
    [SerializeField] AudioSource _water;
    [Tooltip("Источник зацикленного ветра.")]
    [SerializeField] AudioSource _wind;
    [Tooltip("Источник разовых звуков посадки.")]
    [SerializeField] AudioSource _impact;
    [Tooltip("Звуки посадки, выбираются случайно.")]
    [SerializeField] AudioClip[] _landingClips;
    [Tooltip("Звук жёсткой посадки (удар в верхней половине шкалы).")]
    [SerializeField] AudioClip _hardLandingClip;

    [Tooltip("Громкость воды на полной скорости.")]
    [SerializeField, Range(0f, 1f)] float _waterVolume = 0.55f;
    [Tooltip("Громкость ветра на полной скорости.")]
    [SerializeField, Range(0f, 1f)] float _windVolume = 0.6f;
    [Tooltip("Громкость самой жёсткой посадки.")]
    [SerializeField, Range(0f, 1f)] float _landingVolume = 0.9f;
    [Tooltip("Скорость, с которой слышен ветер, м/с.")]
    [SerializeField] float _windFromSpeed = 8f;
    [Tooltip("Скорость, на которой вода и ветер достигают полной громкости, м/с.")]
    [SerializeField] float _fullSpeed = 28f;
    [Tooltip("Удар поперёк горки слабее этого не слышен и не ощущается, м/с.")]
    [SerializeField] float _minImpact = 3f;
    [Tooltip("Удар поперёк горки, при котором звук и вибрация полные, м/с.")]
    [SerializeField] float _fullImpact = 14f;
    [Tooltip("За сколько секунд меняется громкость.")]
    [SerializeField] float _fadeTime = 0.12f;
    [Tooltip("Наименьший промежуток между звуками посадки, с.")]
    [SerializeField] float _impactCooldown = 0.25f;
    [Tooltip("Вибрация телефона при посадке.")]
    [SerializeField] bool _vibrate = true;

    bool _subscribed;
    float _waterVel, _windVel;
    float _nextImpactTime;

    void OnDisable()
    {
        if (_subscribed && _player != null)
            _player.Landed -= OnLanded;
        _subscribed = false;
    }

    void Update()
    {
        if (_player == null)
            _player = FindFirstObjectByType<PlayerView>();
        if (_player == null)
            return;
        if (!_subscribed)
        {
            _player.Landed += OnLanded;
            _subscribed = true;
        }

        var rb = _player.Rigidbody;
        // Пауза и экран загрузки (тело заморожено) — тишина.
        bool active = !RideHud.IsPaused && rb != null && !rb.isKinematic;
        bool riding = active && _player.IsOnSlide;
        float speed = !active ? 0f : riding ? _player.RideSpeed : rb.linearVelocity.magnitude;
        float amount = Mathf.Clamp01(speed / Mathf.Max(_fullSpeed, 0.1f));
        float wind = active ? Mathf.InverseLerp(_windFromSpeed, _fullSpeed, speed) : 0f;

        // В полёте воды под телом нет, ветер слышен сильнее.
        Fade(_water, riding ? Mathf.Lerp(0.25f, 1f, amount) * _waterVolume : 0f, ref _waterVel);
        Fade(_wind, wind * _windVolume * (riding ? 0.65f : 1f), ref _windVel);
        if (_water != null)
            _water.pitch = Mathf.Lerp(0.9f, 1.25f, amount);
        if (_wind != null)
            _wind.pitch = Mathf.Lerp(0.85f, 1.3f, wind);
    }

    void Fade(AudioSource source, float target, ref float velocity)
    {
        if (source != null)
            source.volume = Mathf.SmoothDamp(source.volume, target, ref velocity, _fadeTime, Mathf.Infinity, Time.unscaledDeltaTime);
    }

    void OnLanded(float impact, float airTime)
    {
        if (impact < _minImpact || Time.time < _nextImpactTime)
            return;
        _nextImpactTime = Time.time + _impactCooldown;

        float strength = Mathf.InverseLerp(_minImpact, _fullImpact, impact);
        AudioClip clip = strength > 0.5f && _hardLandingClip != null
            ? _hardLandingClip
            : _landingClips != null && _landingClips.Length > 0 ? _landingClips[Random.Range(0, _landingClips.Length)] : null;
        if (_impact != null && clip != null)
        {
            _impact.pitch = Random.Range(0.92f, 1.08f);
            _impact.PlayOneShot(clip, Mathf.Lerp(0.3f, 1f, strength) * _landingVolume);
        }
        if (_vibrate)
            RideHaptics.Impact(Mathf.Lerp(0.25f, 1f, strength));
    }
}
