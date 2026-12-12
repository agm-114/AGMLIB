namespace AGMLIB.Dynamic_Systems.Area
{
    public class BasicEffect : MonoBehaviour
    {
        //[SerializeField] protected BaseFilter ShipFilter;
        [HideInInspector]
        public AreaEffect AreaEffect;
        public virtual bool RequireUpdate => false;
        public virtual bool RequireRange => false;

        public float Range = 0;
        protected bool Active => AreaEffect.active && AreaEffect.InGame;

        public virtual void AreaUpdate()
        {

        }
        public virtual void Enter(MonoBehaviour target)
        {

        }

        public virtual void Exit(MonoBehaviour target)
        {

        }

        public virtual void Setup()
        {

        }
        public virtual void FixedUpdate()
        {
            //Debug.LogError("Default Fixed Update");
        }
    }

    public class GenericBasicEffect<TargetObject> : BasicEffect where TargetObject : MonoBehaviour
    {


        [HideInInspector]
        public HashSet<TargetObject> Targets = new();
        private bool _clearedOnDeactivation;

        public override void Enter(MonoBehaviour target)
        {
            if (target is TargetObject targetObject)
                Targets.Add(targetObject);
        }

        public virtual void ApplyEffect(TargetObject target)
        {

        }

        public override void AreaUpdate()
        {
            bool active = Active;
            if (!active && _clearedOnDeactivation)
                return;

            _clearedOnDeactivation = !active;
            foreach (TargetObject target in Targets)
            {
                if (target == null)
                    continue;

                if (active)
                    ApplyEffect(target);
                else
                    ClearEffect(target);
            }
        }

        public override void FixedUpdate()
        {
            if (!Active)
                return;

            _clearedOnDeactivation = false;
            foreach (TargetObject target in Targets)
            {
                if (target != null)
                    TargetFixedUpdate(target);
            }
        }

        public virtual void TargetFixedUpdate(TargetObject target)
        {

        }
        public virtual void ClearEffect(TargetObject target)
        {

        }

        public override void Exit(MonoBehaviour target)
        {
            if (target is TargetObject typed && Targets.Remove(typed) && typed && !_clearedOnDeactivation)
                OnTargetExit(typed);
        }

        // Effects that need a grace period can defer cleanup after membership ends.
        protected virtual void OnTargetExit(TargetObject target) => ClearEffect(target);
    }
}
