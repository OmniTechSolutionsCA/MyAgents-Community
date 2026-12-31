import Selvage.Program.Tactic
import Std.Tactic.BVDecide

/-!
# Asking a SAT solver for an input that violates a rule

`sel_oracle n` writes the conditions of a rule about numbers as a statement about bit vectors and gives it to `bv_decide`. What matters is
the assignment in its error message: the inputs are run on the assembly, and only what the assembly confirms counts. The translation is
therefore not proven, and a success leaves the goal as it was: `bv_decide` rests on an axiom that no rule may use.
-/

namespace Selvage.Program
open Lean Meta Elab Tactic

private def hasProduct : Term → Bool
  | .mul (.lit _) b | .mul b (.lit _) => hasProduct b
  | .mul _ _ | .quot _ _ => true
  | .add a b | .sub a b | .eq a b | .lt a b | .le a b | .iff a b | .and a b | .or a b | .band a b => hasProduct a || hasProduct b
  | .div a _ | .mod a _ | .wrap32 a | .wrap64 a | .uns32 a | .uns64 a | .flag a | .not a => hasProduct a
  | .ite p a b => hasProduct p || hasProduct a || hasProduct b
  | _ => false

private def conditionHas (f : Term → Bool) : VC → Bool
  | .done g => f g
  | .fail => false
  | .need p r | .assume p r => f p || conditionHas f r
  | .fork p a b => f p || conditionHas f a || conditionHas f b
  | .all a b => conditionHas f a || conditionHas f b

/-- The integers of the terms in `w` bits, enough for sums and differences of 64-bit numbers, or for products as well. -/
private partial def integer (w : Nat) (vars : Array Lean.Term) (t : Term) : MacroM Lean.Term := do
  let int := integer w vars
  let width := quote w
  match t with
  | .lit n => if n < 0 then `(-(BitVec.ofNat $width $(quote n.natAbs))) else `(BitVec.ofNat $width $(quote n.natAbs))
  | .arg n => match vars[n]? with
    | some x => `(BitVec.signExtend $width $x)
    | none => Macro.throwError "no such argument"
  | .add a b => `($(← int a) + $(← int b))
  | .sub a b => `($(← int a) - $(← int b))
  | .mul a b => `($(← int a) * $(← int b))
  -- Rounded down: without the remainder the division is exact. A constant divisor is positive.
  | .div a k => `(BitVec.sdiv ($(← int a) - $(← int (.mod a k))) (BitVec.ofNat $width $(quote k.toNat)))
  | .mod a k => `(BitVec.smod $(← int a) (BitVec.ofNat $width $(quote k.toNat)))
  | .quot a b => `(BitVec.sdiv $(← int a) $(← int b))
  | .band a b => `($(← int a) &&& $(← int b))
  | .wrap32 a => `(BitVec.signExtend $width (BitVec.setWidth 32 $(← int a)))
  | .wrap64 a => `(BitVec.signExtend $width (BitVec.setWidth 64 $(← int a)))
  | .uns32 a => `(BitVec.setWidth $width (BitVec.setWidth 32 $(← int a)))
  | .uns64 a => `(BitVec.setWidth $width (BitVec.setWidth 64 $(← int a)))
  | .flag p => `(bif $(← truth p) then BitVec.ofNat $width 1 else BitVec.ofNat $width 0)
  | .ite p a b => `(bif $(← truth p) then $(← int a) else $(← int b))
  | _ => Macro.throwError "the rule is not about numbers alone"
where
  truth (t : Term) : MacroM Lean.Term := do
    let int := integer w vars
    match t with
    | .tt => `(true)
    | .ff => `(false)
    | .eq a b => `($(← int a) == $(← int b))
    | .lt a b => `(BitVec.slt $(← int a) $(← int b))
    | .le a b => `(BitVec.sle $(← int a) $(← int b))
    | .iff p q => `($(← truth p) == $(← truth q))
    | .not p => `(!$(← truth p))
    | .and p q => `($(← truth p) && $(← truth q))
    | .or p q => `($(← truth p) || $(← truth q))
    | _ => Macro.throwError "the rule is not about numbers alone"

private partial def condition (w : Nat) (vars : Array Lean.Term) : VC → MacroM Lean.Term
  | .done g => integer.truth w vars g
  | .fail => `(false)
  | .need p r => do `($(← integer.truth w vars p) && $(← condition w vars r))
  | .assume p r => do `(!$(← integer.truth w vars p) || $(← condition w vars r))
  | .fork p a b => do `(bif $(← integer.truth w vars p) then $(← condition w vars a) else $(← condition w vars b))
  | .all _ _ => Macro.throwError "the rule is not about numbers alone"

/-- Reports an assignment that violates the rule, as the error of `bv_decide`. -/
elab "sel_oracle " fuel:num : tactic => withMainContext do
  let goal ← getMainGoal
  let some (c, body) := (← whnfR (← instantiateMVars (← goal.getType))).app2? ``Contract.Obligation | throwError "not a rule about a program"
  let rule : Contract ← readValue c
  let some p := load (← readValue body) | throwError "the body does not decode"
  let vc := conditions rule p fuel.getNat
  let names := (Array.range rule.params.length).map fun n => mkIdent (.mkSimple s!"input{n}")
  let w := if conditionHas hasProduct vc then 130 else 68
  let statement ← liftMacroM (condition w (names.map (⟨·.raw⟩)) vc)
  let binders ← names.mapM fun x => `(bracketedBinder| ($x : BitVec 64))
  evalTactic (← `(tactic| (
    have : ∀ $binders*, $statement = true := by
      intro $names*
      bv_decide (timeout := 20))))

end Selvage.Program
