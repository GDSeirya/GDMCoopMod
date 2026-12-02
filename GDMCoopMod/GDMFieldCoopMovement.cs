using BepInEx.Configuration;
using Game;
using HarmonyLib;
using UnityEngine;

namespace GDMCoopMod
{
    /// <summary>
    /// Config for overworld movement of coop characters.
    /// Lives in the plugin's normal config file (BepInEx/config/gdm.coopmod.cfg).
    /// </summary>
    public static class GDMFieldMovementSettings
    {
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<float> LeashRadius;
        public static ConfigEntry<float> ReturnRadius;
        public static ConfigEntry<float> RunThreshold;

        public static void Init(ConfigFile config)
        {
            Enabled = config.Bind(
                "Overworld Movement", "Enabled", true,
                "Let coop players walk their own character around the overworld with their left stick. " +
                "Characters stay within the leash radius of the host, and the game's own follow AI takes over " +
                "during bodyguards (auto-defeating weak enemies using bodyguard, called cut-in in code), events, " +
                "and when a player falls too far behind.");

            LeashRadius = config.Bind(
                "Overworld Movement", "Leash Radius", 8f,
                new ConfigDescription(
                    "Maximum distance a coop character can walk away from the host. Further movement slides along the edge.",
                    new AcceptableValueRange<float>(2f, 30f)));

            ReturnRadius = config.Bind(
                "Overworld Movement", "Return Radius", 16f,
                new ConfigDescription(
                    "If a coop character ends up further than this from the host (host teleported, cut-in ended far away, etc.), " +
                    "the game's follow AI brings them back until they are inside the leash radius again.",
                    new AcceptableValueRange<float>(4f, 60f)));

            RunThreshold = config.Bind(
                "Overworld Movement", "Run Threshold", 0.85f,
                new ConfigDescription(
                    "How far the left stick must be pushed before the character runs instead of walks.",
                    new AcceptableValueRange<float>(0.1f, 1f)));
        }
    }

    /// <summary>
    /// Overworld movement for coop characters.
    ///
    /// The game moves follower party members through FieldAIController: AIRun picks and runs a behavior
    /// (follow the leader, cut-in, ...), then AIMoveRun turns the AI's move result into
    /// FieldCharacterController.OnMove(...). We replace both for characters that have a coop controller
    /// assigned, EXCEPT when the game needs the AI:
    ///   - a cut-in is running (FieldPartyAIController.StartCutin sets the character's StuckTarget, and
    ///     FieldCutinTask.BreakCutin clears it again, so StuckTarget != null means "cut-in in progress"),
    ///   - the character is in the Cut-in state,
    ///   - the field is not in free-input mode (events, conversations, transitions),
    ///   - the character is further than the return radius from the host (until back inside the leash).
    /// While yielding, we do nothing, so the game's own AI behaviors run exactly as they would without the mod.
    /// </summary>
    public static class GDMFieldCoopMovement
    {
        // Note that party members can walk, this ability is preserved
        private const float StickDeadzone = 0.2f;

        // Per party index: true while the follow AI is bringing this character back to the host.
        private static readonly bool[] returning = new bool[4];

        /// <summary>
        /// Decides whether the coop stick should drive this AI controller right now.
        /// Returns false when the game's own AI should run untouched.
        /// </summary>
        public static bool TryGetCoopControl(
            FieldAIController ai,
            out FieldPlayer player,
            out int controllerIndex,
            out FieldPlayer leader)
        {
            player = null;
            leader = null;
            controllerIndex = -1;

            if (GDMFieldMovementSettings.Enabled == null || !GDMFieldMovementSettings.Enabled.Value) return false;
            if (GDMCoopPlugin.VirtualControllers == null) return false;
            if (ai == null || ai.OwnerObject == null) return false;

            // Only party members (FieldPlayer), never NPCs or enemies.
            player = ai.OwnerObject.TryCast<FieldPlayer>();
            if (player == null) return false;

            FieldManager field = FieldManager.Instance;
            if (field == null) return false;

            // Free input only: events, conversations, scene transitions etc. use the normal AI.
            if (!field.IsInputOperation()) return false;

            // Disable logic when battle is active so it does not fight the battle patches.
            BattleManager battle = BattleManager.GetInstance();
            if (battle != null && battle.battlePlayerList != null && battle.battlePlayerList.Count > 0) return false;

            leader = field.GetControlPlayer();
            if (leader == null || leader.Pointer == player.Pointer) return false;

            int partyIndex = GetPartyIndex(player, field);
            if (partyIndex < 0) return false;

            // Controller 0 is the host's real input, which already drives the leader, drop inputs when this occurs.
            controllerIndex = GDMControllerRouting.GetControllerForParty(partyIndex);
            if (controllerIndex < 1) return false;

            // Pause coop movement and let the game's AI run the cut-in when it happens
            if (IsCutinActive(ai, player))
            {
                return false;
            }

            // Leash: too far from the host -> let the follow AI walk/warp them back
            float distance = FlatDistance(player.transform.position, leader.transform.position);
            if (distance > GDMFieldMovementSettings.ReturnRadius.Value)
            {
                returning[partyIndex] = true;
            }
            else if (returning[partyIndex] && distance <= GDMFieldMovementSettings.LeashRadius.Value)
            {
                returning[partyIndex] = false; // back in range, hand control back to the player
            }

            if (returning[partyIndex]) return false;

            return true;
        }

        /// <summary>
        /// True while the game is running (or about to run) a cut-in for this character.
        /// </summary>
        private static bool IsCutinActive(FieldAIController ai, FieldPlayer player)
        {
            // Set by FieldPartyAIController.StartCutin, cleared by FieldCutinTask.BreakCutin.
            if (ai.StuckTarget != null) return true;

            FieldCharacterController controller = player.GetCharacterController();
            if (controller != null)
            {
                int cutin = (int)FieldCharacterState.Cutin;
                if (controller.CurrentState == cutin || controller.NextState == cutin) return true;
            }

            return false;
        }

        /// <summary>
        /// Drives the character from the coop controller's left stick, clamped to the leash.
        /// </summary>
        public static void Drive(FieldPlayer player, FieldPlayer leader, int controllerIndex)
        {
            FieldCharacterController controller = player.GetCharacterController();
            if (controller == null) return;

            GDMVirtualControllerState state = GDMCoopPlugin.VirtualControllers.GetState(controllerIndex);
            Vector2 stick = state != null ? state.Move : Vector2.zero;
            float magnitude = Mathf.Clamp01(stick.magnitude);

            Vector3 flatForward = player.transform.forward;
            flatForward.y = 0f;
            if (flatForward.sqrMagnitude < 0.0001f) flatForward = Vector3.forward;
            flatForward.Normalize();

            // No input: stop, like the AI's "arrived" result (move rate 0).
            if (magnitude < StickDeadzone)
            {
                controller.OnMove(flatForward, 0f, 0f, false);
                return;
            }

            Vector3 direction = CameraRelative(stick);

            // Leash: at the edge, remove the outward part of the movement so the character slides along it.
            Vector3 offset = player.transform.position - leader.transform.position;
            offset.y = 0f;
            float distance = offset.magnitude;
            float leash = GDMFieldMovementSettings.LeashRadius.Value;
            if (distance >= leash && distance > 0.001f)
            {
                Vector3 radial = offset / distance;
                float outward = Vector3.Dot(direction, radial);
                if (outward > 0f)
                {
                    direction -= radial * outward;
                }
            }

            if (direction.sqrMagnitude < 0.0001f)
            {
                controller.OnMove(flatForward, 0f, 0f, false);
                return;
            }

            direction.Normalize();
            bool run = magnitude >= GDMFieldMovementSettings.RunThreshold.Value;
            controller.OnMove(direction, magnitude, 1f, run);
        }

        private static Vector3 CameraRelative(Vector2 stick)
        {
            Camera cam = Camera.main;
            Vector3 forward = cam != null ? cam.transform.forward : Vector3.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;
            forward.Normalize();

            Vector3 right = Vector3.Cross(Vector3.up, forward);
            return right * stick.x + forward * stick.y;
        }

        private static float FlatDistance(Vector3 a, Vector3 b)
        {
            a.y = 0f;
            b.y = 0f;
            return Vector3.Distance(a, b);
        }

        // Party order on the overworld is the same order the battle uses: PartyManager's battle members.
        private static int GetPartyIndex(FieldPlayer player, FieldManager field)
        {
            PartyManager party = PartyManager.Instance;
            if (party == null) return -1;

            var members = party.GetBattleMembers();
            if (members == null) return -1;

            for (int i = 0; i < members.Length && i < 4; i++)
            {
                PlayerID id = members[i];
                if (id == PlayerID.INVALID) continue;

                FieldPlayer candidate = field.GetFieldPlayer(id);
                if (candidate != null && candidate.Pointer == player.Pointer) return i;
            }
            return -1;
        }
    }

    /// <summary>
    /// Stops the follow AI (which would also warp the character back to the leader) while a coop
    /// player is in control. When the game needs the AI (cut-in, events, too far away) the original runs.
    /// </summary>
    [HarmonyPatch(typeof(FieldAIController), "AIRun")]
    public static class FieldAIRunPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(FieldAIController __instance)
        {
            FieldPlayer player;
            FieldPlayer leader;
            int controllerIndex;
            if (!GDMFieldCoopMovement.TryGetCoopControl(__instance, out player, out controllerIndex, out leader))
            {
                return true; // game AI runs normally
            }

            return false; // coop player is steering; skip the follow behavior
        }
    }

    /// <summary>
    /// Replaces the AI's move output with the coop stick while a coop player is in control.
    /// </summary>
    [HarmonyPatch(typeof(FieldAIController), "AIMoveRun")]
    public static class FieldAIMoveRunPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(FieldAIController __instance)
        {
            FieldPlayer player;
            FieldPlayer leader;
            int controllerIndex;
            if (!GDMFieldCoopMovement.TryGetCoopControl(__instance, out player, out controllerIndex, out leader))
            {
                return true; // game AI runs normally
            }

            GDMFieldCoopMovement.Drive(player, leader, controllerIndex);
            return false;
        }
    }
}