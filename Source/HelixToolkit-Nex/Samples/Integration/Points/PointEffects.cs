using HelixToolkit.Nex.Material;

/// <summary>
/// A compute shader that animates any point cloud of the demo, with the initial slider values.
/// </summary>
/// <param name="Shader">The shader, or <c>null</c> to draw the original points.</param>
internal sealed record PointEffect(
    string Name,
    string Description,
    PointComputeShader? Shader,
    float Speed = 1f,
    float Strength = 1f
);

/// <summary>
/// Examples of <see cref="PointComputeShader"/>. The demo sets these parameters:
/// <list type="bullet">
/// <item><c>getParameter(0)</c>: center (xyz) and radius (w) of the original points</item>
/// <item><c>getParameter(1)</c>: animation phase (x), which advances with the speed slider, and strength (y)</item>
/// </list>
/// Every frame starts with the original points, so all effects are functions of the phase and the point index.
/// </summary>
internal static class PointEffects
{
    /// <summary>Functions for all effects, passed as additional code.</summary>
    private const string Common = """
        const float TAU = 6.2831853;

        vec3 center() { return getParameter(0).xyz; }
        float radius() { return getParameter(0).w; }
        float phase() { return getParameter(1).x; }
        float strength() { return getParameter(1).y; }

        // Random number from 0 to 1 that is always the same for a point
        float random(uint i, uint seed) {
            uint h = i * 747796405u + seed * 2891336453u + 1u;
            h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
            return float((h >> 22u) ^ h) / 4294967295.0;
        }

        // Evenly distributed coordinates from 0 to 1, for wrapping points around a surface
        vec2 surface(uint i) {
            return vec2((float(i) + 0.5) / float(getPointCount()), fract(float(i % 100000u) * 0.61803399));
        }

        vec3 onSphere(vec2 uv) {
            float y = 1.0 - 2.0 * uv.x;
            float r = sqrt(max(0.0, 1.0 - y * y));
            return vec3(cos(uv.y * TAU) * r, y, sin(uv.y * TAU) * r);
        }

        vec2 rotate(vec2 p, float angle) {
            float c = cos(angle);
            float s = sin(angle);
            return vec2(c * p.x - s * p.y, s * p.x + c * p.y);
        }

        vec3 rainbow(float hue) {
            return 0.55 + 0.45 * cos(TAU * (hue + vec3(0.0, 0.33, 0.67)));
        }
        """;

    // Four shapes that the points visit in turn
    private const string Shapes = """
        vec3 knot(float t) {
            return vec3(sin(t) + 2.0 * sin(2.0 * t), cos(t) - 2.0 * cos(2.0 * t), -sin(3.0 * t)) * 0.3;
        }

        vec3 getShape(uint shape, uint i) {
            vec2 uv = surface(i);
            vec2 angle = uv * TAU;
            switch (shape % 4u) {
                case 0u:
                    return onSphere(uv);
                case 1u: { // Trefoil knot
                    vec3 p = knot(angle.x);
                    vec3 tangent = normalize(knot(angle.x + 0.01) - p);
                    vec3 side = normalize(cross(tangent, vec3(0.0, 0.0, 1.0)));
                    return p + 0.16 * (cos(angle.y) * side + sin(angle.y) * cross(tangent, side));
                }
                case 2u: { // Cube
                    vec2 q = vec2(random(i, 1u), random(i, 2u)) * 1.5 - 0.75;
                    float s = (i & 1u) == 0u ? 0.75 : -0.75;
                    uint axis = (i / 2u) % 3u;
                    return axis == 0u ? vec3(s, q) : axis == 1u ? vec3(q.x, s, q.y) : vec3(q, s);
                }
                default: { // Torus
                    float r = 0.75 + 0.28 * cos(angle.y);
                    return vec3(cos(angle.x) * r, 0.28 * sin(angle.y), sin(angle.x) * r);
                }
            }
        }
        """;

    public static readonly PointEffect[] All =
    [
        new("None", "The original points", null),
        new(
            "Ocean",
            "Several waves and ripples, with foam on the crests",
            new PointComputeShader(
                "Ocean",
                """
                    vec2 p = (position.xz - center().xz) / radius();
                    float t = phase();
                    float height = 0.45 * sin(p.x * 5.0 + t * 1.3)
                        + 0.30 * sin(dot(p, vec2(3.0, 7.0)) - t * 1.7)
                        + 0.15 * sin(dot(p, vec2(-11.0, 8.0)) + t * 2.9);
                    float dist = length(p);
                    height += 0.8 * sin(dist * 18.0 - t * 4.0) * exp(-dist * 4.0);
                    position.y += height * strength() * radius() * 0.12;
                    vec3 water = mix(vec3(0.0, 0.08, 0.45), vec3(0.0, 0.75, 0.85), smoothstep(-0.9, 0.5, height));
                    color = vec4(mix(water, vec3(1.0), smoothstep(0.45, 1.0, height)), 1.0);
                """,
                Common
            )
        ),
        new(
            "Dissolve",
            "A wave front tears the cloud apart and puts it together again",
            new PointComputeShader(
                "Dissolve",
                """
                    vec3 p = (position - center()) / radius();
                    // The front moves up while the cloud dissolves, and again while it recovers
                    float front = sin(phase() * 0.8 - p.y * 1.5 + random(index, 0u) * 0.5);
                    float amount = smoothstep(0.0, 1.0, front) * strength();
                    vec3 direction = onSphere(vec2(random(index, 1u), random(index, 2u)));
                    p += (normalize(p + 0.001) * 0.4 + direction * 0.5) * amount;
                    p.xz = rotate(p.xz, amount * (1.0 + 2.0 * random(index, 3u)));
                    position = center() + p * radius();
                    // Glows where the front passes
                    float glow = exp(-20.0 * front * front);
                    color.rgb = mix(color.rgb, vec3(1.0, 0.45, 0.1), clamp(glow + amount * 0.5, 0.0, 1.0));
                """,
                Common
            )
        ),
        new(
            "Swarm",
            "The points drift through a turbulent flow like fireflies",
            new PointComputeShader(
                "Swarm",
                """
                    vec3 p = (position - center()) / radius();
                    for (uint octave = 0u; octave < 3u; ++octave) {
                        float scale = exp2(float(octave));
                        vec3 q = p * scale * 2.5 + phase() * (0.4 + 0.2 * float(octave));
                        p += strength() * 0.22 / scale * vec3(
                            sin(q.y) + cos(q.z * 1.3), sin(q.z) + cos(q.x * 1.3), sin(q.x) + cos(q.y * 1.3));
                    }
                    position = center() + p * radius();
                    float blink = pow(0.5 + 0.5 * sin(phase() * 3.0 + random(index, 0u) * TAU), 6.0);
                    color.rgb = color.rgb * 0.35 + vec3(1.0, 0.9, 0.3) * blink;
                """,
                Common
            )
        ),
        new(
            "Light Stream",
            "The points move along their own order, and pulses of light run ahead",
            new PointComputeShader(
                "LightStream",
                """
                    // Move from one original point to the next one
                    uint count = getPointCount();
                    float distance = phase() * float(count) * 0.02;
                    uint from = (index + uint(distance) % count) % count;
                    uint to = min(from + 1u, count - 1u);
                    position = mix(getSourcePosition(from), getSourcePosition(to), fract(distance));

                    float along = float(from) / float(count);
                    float pulse = pow(fract(along * 4.0 - phase() * 0.5), 8.0);
                    // Scatter some points around the stream
                    vec3 direction = onSphere(vec2(random(index, 1u), random(index, 2u)));
                    float spread = pow(random(index, 3u), 4.0);
                    position += direction * radius() * strength() * (0.02 + 0.15 * spread + 0.05 * pulse);
                    color.rgb = rainbow(along + phase() * 0.05) * (0.25 + 0.4 * (1.0 - spread)) + pulse;
                """,
                Common
            )
        ),
        new(
            "Shape Morph",
            "Sphere, trefoil knot, cube and torus. The strength is the swirl between them",
            new PointComputeShader(
                "ShapeMorph",
                """
                    float cycle = phase() * 0.25;
                    uint shape = uint(cycle);
                    // Rest first. Then the points leave one after another
                    float delay = surface(index).x * 0.5;
                    float t = smoothstep(0.0, 1.0, clamp((fract(cycle) - 0.35 - delay * 0.6) / 0.35, 0.0, 1.0));
                    vec3 p = mix(getShape(shape, index), getShape(shape + 1u, index), t);

                    float flight = sin(t * TAU * 0.5) * strength();
                    p.xz = rotate(p.xz, phase() * 0.4 + flight * 2.5);
                    p *= 1.0 + flight * (0.2 + 0.6 * random(index, 3u));
                    position = center() + p * radius() * 0.8;
                    color.rgb = rainbow(surface(index).x + cycle * 0.3) + flight * 0.5;
                """,
                Common + Shapes
            )
        ),
        new(
            "Galaxy",
            "Stars orbit faster near the core and gather in spiral arms",
            new PointComputeShader(
                "Galaxy",
                """
                    float r = pow(random(index, 0u), 0.7);
                    float angle = random(index, 1u) * TAU + phase() * 0.25 / (0.15 + r);
                    // The arms are waves that the stars pass through, so they never wind up
                    float arm = 2.0 * (angle + 2.2 * log(r + 0.1) - phase() * 0.12);
                    angle -= 0.45 * min(strength(), 1.0) * sin(arm);
                    float inArm = 0.5 + 0.5 * cos(arm);

                    float thickness = 0.03 + 0.22 * exp(-r * 6.0);
                    float height = (random(index, 2u) + random(index, 3u) - 1.0) * thickness;
                    vec3 p = vec3(cos(angle) * r, height, sin(angle) * r);
                    p.yz = rotate(p.yz, -0.7); // Tilt it toward the camera of the demo
                    position = center() + p * radius();

                    float kind = random(index, 4u);
                    vec3 star = mix(vec3(0.25, 0.4, 1.0), vec3(0.9, 0.3, 0.7), step(0.85, kind));
                    star = mix(star, vec3(1.0, 0.8, 0.45), exp(-r * 4.5));
                    float twinkle = 0.7 + 0.3 * sin(getTime() * 4.0 + kind * 100.0);
                    color = vec4(star * (0.3 + 0.9 * inArm * inArm) * twinkle, 1.0);
                """,
                Common
            )
        ),
        new(
            "Vortex",
            "A tornado that lifts the points in a widening funnel",
            new PointComputeShader(
                "Vortex",
                """
                    float height = fract(random(index, 0u) + phase() * (0.05 + 0.1 * random(index, 1u)));
                    float funnel = 0.08 + 0.7 * height * height;
                    float r = funnel * (0.75 + 0.5 * random(index, 2u) * random(index, 3u));
                    float angle = random(index, 4u) * TAU + phase() * 0.6 / (0.15 + r);
                    // The funnel bends as it moves
                    vec2 bend = 0.15 * strength() * vec2(sin(height * 4.0 + phase()), cos(height * 3.0 + phase() * 0.7));
                    vec3 p = vec3(cos(angle) * r + bend.x, height * 2.0 - 1.0, sin(angle) * r + bend.y);
                    position = center() + p * radius();
                    float fade = smoothstep(0.0, 0.1, height) * (1.0 - smoothstep(0.85, 1.0, height));
                    color = vec4(mix(vec3(0.9, 0.5, 0.2), vec3(0.5, 0.8, 1.0), height) * fade, 1.0);
                """,
                Common
            )
        ),
        new(
            "Fireworks",
            "Rockets rise and burst. The strength is the gravity",
            new PointComputeShader(
                "Fireworks",
                """
                    const uint rockets = 6u;
                    uint rocket = index % rockets;
                    float time = phase() * 0.3 + float(rocket) / float(rockets);
                    uint launch = uint(time) * rockets + rocket;
                    float life = fract(time);

                    // Different for every launch, but the same for all points of the rocket
                    vec3 burst = vec3(random(launch, 1u) * 1.4 - 0.7, random(launch, 2u) * 0.6, random(launch, 3u) * 1.4 - 0.7);
                    vec3 ground = vec3(burst.x * 0.5, -1.0, burst.z * 0.5);
                    vec3 tint = rainbow(random(launch, 4u));

                    const float rise = 0.3;
                    vec3 p;
                    if (life < rise) {
                        // A short trail of sparks behind the rocket
                        float t = max(0.0, life / rise - 0.15 * random(index, 5u));
                        p = mix(ground, burst, 1.0 - (1.0 - t) * (1.0 - t));
                        p.xz += (vec2(random(index, 6u), random(index, 7u)) - 0.5) * 0.03;
                        color = vec4(1.0, 0.7, 0.3, 1.0);
                    } else {
                        float t = (life - rise) / (1.0 - rise);
                        vec3 direction = onSphere(vec2(random(index, 5u), random(index, 6u)));
                        float speed = 0.55 * (0.7 + 0.3 * random(index, 7u));
                        p = burst + direction * speed * (1.0 - exp(-4.0 * t));
                        p.y -= 0.5 * strength() * t * t;
                        float sparkle = step(0.35 * t, random(index, 8u + uint(life * 60.0)));
                        float fade = (1.0 - t) * (1.0 - t);
                        color = vec4(mix(tint, vec3(1.0), exp(-t * 12.0)) * fade * sparkle * 1.5, 1.0);
                    }
                    position = center() + p * radius();
                """,
                Common
            )
        ),
    ];

    public static readonly string[] Names = [.. All.Select(effect => effect.Name)];

    public static int IndexOf(string name) => Array.IndexOf(Names, name);
}
