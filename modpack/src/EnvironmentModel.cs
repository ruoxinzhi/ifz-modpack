using System;
using System.Reflection;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// One sample of the world's physical state. The vanilla game computes all of this for the
    /// sky and the tooltips, then throws it away: the weather panel literally prints "low
    /// temperature affects production efficiency" while no code applies any penalty. This model
    /// is the missing link - it turns the weather controller's numbers into the handful of
    /// derived values the gameplay layers need (how cold it is, how loud a shot carries, how
    /// likely a wound festers, how much heating the colony must burn).
    /// </summary>
    public sealed class EnvSnapshot
    {
        public bool Valid;
        public float Temperature = 10f;
        public float Precipitation;
        public float Clouds;
        public float Wind;          // m/s
        public float Cold;          // 0..1, 0 at the cold threshold, 1 at the coldest ramp point
        public float Heat;          // 0..1
        public float Storm;         // 0..1
        public float Wet;           // 0..1, rain or snow falling
        public float Wind01;        // 0..1 over 20 m/s
        public bool Snowing;
        public bool Night;
        public bool Winter;
        public string Regime = "clear";

        public override string ToString()
        {
            return Regime + " " + Temperature.ToString("0.0") + "C"
                   + " rain=" + Precipitation.ToString("0.0")
                   + " wind=" + Wind.ToString("0.0")
                   + " cold=" + Cold.ToString("0.00")
                   + " heat=" + Heat.ToString("0.00");
        }
    }

    /// <summary>Pure conversion functions. No game objects, no side effects - unit tested.</summary>
    public static class EnvMath
    {
        public static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }

        /// <summary>0 at "from", 1 at "to". Works with descending ranges (cold uses 6 -> -14).</summary>
        public static float Ramp(float value, float from, float to)
        {
            float span = to - from;
            if (Math.Abs(span) < 0.0001f) return value >= to ? 1f : 0f;
            return Clamp01((value - from) / span);
        }

        public static float Cold(float temperature, WeatherSection s)
        {
            if (s == null) return 0f;
            return Ramp(temperature, s.ColdTemperature, s.ColdTemperature - s.ColdSpan);
        }

        public static float Heat(float temperature, WeatherSection s)
        {
            if (s == null) return 0f;
            return Ramp(temperature, s.HeatTemperature, s.HeatTemperature + s.HeatSpan);
        }

        /// <summary>1 only when the sky is heavy and it pours hard enough to thunder.</summary>
        public static float Storm(float precipitation, float clouds, float lightningThreshold, float heavyCloudsPercent)
        {
            if (precipitation <= 0f) return 0f;
            float threshold = lightningThreshold > 0.01f ? lightningThreshold : 8f;
            if (precipitation >= threshold)
                return clouds >= heavyCloudsPercent ? 1f : 0.8f;
            float part = precipitation / threshold;
            return Clamp01(part * 0.6f);
        }

        /// <summary>How much water is in the air. Snow counts: it soaks and freezes just as well.</summary>
        public static float Wet(float precipitation, float minPrecipitation)
        {
            if (precipitation <= 0f) return 0f;
            float min = minPrecipitation > 0f ? minPrecipitation : 1f;
            return Clamp01(precipitation / (min * 4f));
        }

        /// <summary>
        /// Cold stress on people working outside: temperature plus wind chill plus being soaked.
        /// </summary>
        public static float Exposure(float cold, float wet, float wind01)
        {
            return Clamp01(cold * 0.75f + wet * 0.20f + wind01 * 0.30f * cold);
        }

        /// <summary>Work penalty after heating. coverage is 0..1 (how much of the fuel demand was met).</summary>
        public static float Efficiency(float cold, float heat, float heatingCoverage, WeatherSection s)
        {
            if (s == null) return 1f;
            float coverage = Clamp01(heatingCoverage);
            float coldPenalty = cold * s.ColdEfficiencyPenalty * (1f - coverage * Clamp01(s.HeatingRelief));
            float heatPenalty = heat * s.HeatEfficiencyPenalty;
            float factor = 1f - coldPenalty - heatPenalty;
            return factor < s.MinEfficiencyFactor ? s.MinEfficiencyFactor : factor;
        }

        /// <summary>Horde appetite. A downpour drowns gunfire; a strong wind carries it further.</summary>
        public static float Aggro(float storm, float wind01, WeatherSection s)
        {
            if (s == null) return 1f;
            float factor = 1f - Clamp01(storm) * s.StormAggroReduction + Clamp01(wind01) * s.WindAggroBonus;
            float top = 1f + s.MaxAggroBonus;
            if (factor > top) factor = top;
            return factor < s.MinAggroFactor ? s.MinAggroFactor : factor;
        }

        /// <summary>Wounds fester faster when the body is cold and wet.</summary>
        public static float InfectionRisk(float cold, float wet, WeatherSection s)
        {
            if (s == null) return 1f;
            return 1f + Clamp01(cold) * s.ColdInfectionBonus + Clamp01(wet) * s.WetInfectionBonus;
        }

        public static bool IsSnowing(float temperature, float precipitation, float minPrecipitation)
        {
            return temperature <= 0f && precipitation > (minPrecipitation > 0f ? minPrecipitation : 1f);
        }

        /// <summary>A readable state name. Used for logs and for the weather-driven branches.</summary>
        public static string Regime(float temperature, float precipitation, float clouds, float cold,
                                    float heat, float storm, float minPrecipitation)
        {
            if (cold >= 0.75f) return IsSnowing(temperature, precipitation, minPrecipitation) ? "blizzard" : "freeze";
            if (heat >= 0.60f) return "heatwave";
            if (storm >= 0.80f) return "storm";
            if (precipitation > (minPrecipitation > 0f ? minPrecipitation : 1f))
                return temperature <= 0f ? "snow" : "rain";
            if (clouds >= 60f) return "overcast";
            return "clear";
        }
    }

    /// <summary>
    /// Owns the current sample. The weather controller is a scene object, so it is captured from
    /// its own Update (the one method that the game is guaranteed to call every frame for it) -
    /// the same capture trick the stockroom and lair ledgers use.
    /// </summary>
    public static class EnvironmentModel
    {
        private static object _controller;
        private static WeatherSection _section;
        private static readonly WeatherSection SamplingDefaults = new WeatherSection();
        private static EnvSnapshot _current = new EnvSnapshot();
        private static float _lastRefresh = -1f;
        private static float _nextResolve = -1f;

        private static PropertyInfo _pSunrise;
        private static PropertyInfo _pSunset;
        private static bool _sunResolved;

        public static EnvSnapshot Current { get { return _current; } }
        public static bool Valid { get { return _current != null && _current.Valid; } }
        public static float Temperature { get { return _current == null ? 10f : _current.Temperature; } }
        public static string Regime { get { return _current == null ? "clear" : _current.Regime; } }

        public static object Controller { get { return _controller; } }

        public static void Capture(object controller)
        {
            if (controller != null) _controller = controller;
        }

        public static void Configure(WeatherSection section)
        {
            _section = section;
            _lastRefresh = -1f;
        }

        public static void Reset()
        {
            _section = null;
            ResetSession();
        }

        public static void ResetSession()
        {
            _controller = null;
            _current = new EnvSnapshot();
            _lastRefresh = -1f;
            _nextResolve = -1f;
        }

        /// <summary>Re-reads the weather controller. Cheap: six field reads, sampled at most every few seconds.</summary>
        public static void Refresh(bool force)
        {
            // Calendar and physical samples remain available to independent consumers.
            // Weather modifiers still require _section in their own accessors.
            WeatherSection s = _section ?? SamplingDefaults;
            float now = Time.unscaledTime;
            float interval = s.SampleSeconds > 0.5f ? s.SampleSeconds : 0.5f;
            if (!force && _lastRefresh >= 0f && now >= _lastRefresh && now - _lastRefresh < interval) return;
            _lastRefresh = now;

            object controller = ResolveController(now);
            if (controller == null) { _current.Valid = false; return; }
            object weather = GameBridge.Member(controller, "CurrentWeather");
            if (weather == null) { _current.Valid = false; return; }

            EnvSnapshot snap = new EnvSnapshot();
            // 0.26.10: WeatherController.CurrentTemperature is the temperature the game itself
            // farms by - it eases from the old weather's value to the new one over the
            // transition (ChangeWeatherState), while CurrentWeather.temperature jumps to the
            // target at once. Reading the same number keeps frost, heating and spoilage in
            // step with the native "too cold to farm" logic. Older builds: fall back.
            snap.Temperature = LiveTemperature(controller, weather);
            snap.Precipitation = Read(weather, "precipitation", 0f);
            snap.Clouds = Read(weather, "clouds", 0f);
            snap.Wind = Read(weather, "windStrength", 0f);
            snap.Wind01 = EnvMath.Clamp01(snap.Wind / 20f);
            snap.Cold = EnvMath.Cold(snap.Temperature, s);
            snap.Heat = EnvMath.Heat(snap.Temperature, s);
            snap.Wet = EnvMath.Wet(snap.Precipitation, s.MinPrecipitation);
            snap.Snowing = EnvMath.IsSnowing(snap.Temperature, snap.Precipitation, s.MinPrecipitation);
            snap.Storm = EnvMath.Storm(snap.Precipitation, snap.Clouds,
                                       s.LightningPrecipitation, s.HeavyCloudsPercent);
            snap.Night = IsNight(GameBridge.Hour);
            snap.Winter = IsWinter(controller);
            snap.Regime = EnvMath.Regime(snap.Temperature, snap.Precipitation, snap.Clouds,
                                         snap.Cold, snap.Heat, snap.Storm, s.MinPrecipitation);
            snap.Valid = true;
            _current = snap;
        }

        private static PropertyInfo _pCurrentTemperature;
        private static Type _temperatureOwner;

        /// <summary>The game's own current temperature, or the weather state's on older builds.</summary>
        public static float LiveTemperature(object controller, object weather)
        {
            if (controller != null)
            {
                Type type = controller.GetType();
                if (type != _temperatureOwner)
                {
                    _temperatureOwner = type;
                    _pCurrentTemperature = type.GetProperty("CurrentTemperature",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_pCurrentTemperature != null && _pCurrentTemperature.PropertyType != typeof(float))
                        _pCurrentTemperature = null;
                }
                if (_pCurrentTemperature != null)
                {
                    try { return (float)_pCurrentTemperature.GetValue(controller, null); }
                    catch (Exception) { }
                }
            }
            return Read(weather, "temperature", 10f);
        }

        public static float EfficiencyFactor(float heatingCoverage)
        {
            if (_section == null || !Valid) return 1f;
            return EnvMath.Efficiency(_current.Cold, _current.Heat, heatingCoverage, _section);
        }

        public static float AggroFactor()
        {
            if (_section == null || !Valid) return 1f;
            return EnvMath.Aggro(_current.Storm, _current.Wind01, _section);
        }

        public static float InfectionRisk
        {
            get
            {
                if (_section == null || !Valid) return 1f;
                return EnvMath.InfectionRisk(_current.Cold, _current.Wet, _section);
            }
        }

        /// <summary>Muzzle failures are only plausible in a real blizzard, never in mild weather.</summary>
        public static bool BlizzardConditions
        {
            get { return Valid && _current.Snowing && _current.Cold >= 0.5f; }
        }

        public static string StatsLine()
        {
            if (!Valid) return "weather | unavailable";
            return "weather | " + _current.Regime
                   + " " + _current.Temperature.ToString("0.0") + "C"
                   + " rain=" + _current.Precipitation.ToString("0.0")
                   + " wind=" + _current.Wind.ToString("0.0")
                   + " cold=" + _current.Cold.ToString("0.00")
                   + " heat=" + _current.Heat.ToString("0.00")
                   + " exposure=" + EnvMath.Exposure(_current.Cold, _current.Wet, _current.Wind01).ToString("0.00")
                   + " aggro=x" + AggroFactor().ToString("0.00")
                   + " infection=x" + InfectionRisk.ToString("0.00");
        }

        private static object ResolveController(float now)
        {
            if (!GameBridge.Alive(_controller)) _controller = null;
            if (_controller != null) return _controller;
            if (_nextResolve >= 0f && now < _nextResolve) return null;
            _nextResolve = now + 5f;
            _controller = GameBridge.Resolve("Controllers.Weather.WeatherController");
            return _controller;
        }

        private static float Read(object weather, string member, float fallback)
        {
            object value = GameBridge.Member(weather, member);
            if (value == null) return fallback;
            try { return Convert.ToSingle(value); }
            catch (Exception) { return fallback; }
        }

        private static bool IsWinter(object controller)
        {
            object season = GameBridge.Member(controller, "CurrentSeason");
            return season != null && string.Equals(season.ToString(), "Winter", StringComparison.Ordinal);
        }

        /// <summary>True when the sun is down, using the game's own sunrise/sunset clock.</summary>
        public static bool IsNight(int hour)
        {
            try
            {
                if (!_sunResolved)
                {
                    _sunResolved = true;
                    Type t = ReflectionUtil.FindType("Controllers.Time.TimeController");
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                    if (t != null)
                    {
                        _pSunrise = t.GetProperty("SunriseHour", flags);
                        _pSunset = t.GetProperty("SunsetHour", flags);
                    }
                }
                if (_pSunrise == null || _pSunset == null) return hour < 6 || hour >= 21;
                float sunrise = Convert.ToSingle(_pSunrise.GetValue(null, null));
                float sunset = Convert.ToSingle(_pSunset.GetValue(null, null));
                return hour < sunrise || hour > sunset;
            }
            catch (Exception) { return hour < 6 || hour >= 21; }
        }
    }
}
