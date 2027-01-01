import Selvage.Program.Conditions

/-!
# Loops over two arrays or lists (ADR-10, ADR-14)

A rule that compares two arrays or lists entry by entry holds for every length. `enterLoop` and `aroundLoop` yield what is left to
show: that every run reaches the head of the loop or returns, and that one pass from the head does the same. The invariant is not
written by anyone. It follows from the rule: before position `i` all entries are the same. `Loop` says which slot counts and which
slots do not change. In any order, "the same" means that an entry of the left one occurs equally often in both, and a method that is
proven to count (`Count.lean`) says how often. `Loop` is a guess; a wrong one leaves conditions open.
`loop_sound` proves that both together give the rule. Nothing here is trusted.
-/

namespace Selvage.Program
open Selvage

/-! ## Conditions -/

/-- What every arrival at `head` has in common. `.i32 .index` marks a slot that counts the passes, `.i32 .tally` one that counts the
    entries found so far, `.junk` one whose value does not matter; the junk of slot `n` has the number `n`, arguments before local variables. -/
structure Loop where
  /-- `false` for a body without a loop: then nothing arrives. -/
  loops : Bool := true
  head : Nat
  args : List SVal
  locals : List SVal
  facts : List Term
  deriving Repr

/-- The slots of an arrival are those of `Loop`, at the position `next` and with the number `tally`. -/
def slotsVC (next : Term) (tally : Option Term) : Nat → List SVal → List SVal → VC → VC
  | _, [], [], rest => rest
  | n, want :: wants, got :: gots, rest => match want with
    | .junk m => if m = n then slotsVC next tally (n + 1) wants gots rest else .fail
    | .i32 .index => match got with
      | .i32 t => .need (.eq t next) (slotsVC next tally (n + 1) wants gots rest)
      | _ => .fail
    | .i32 .tally => match got, tally with
      | .i32 t, some n' => .need (.eq t n') (slotsVC next tally (n + 1) wants gots rest)
      | _, _ => .fail
    | v => if v.fixed = true ∧ got = v then slotsVC next tally (n + 1) wants gots rest else .fail
  | _, _, _, _ => .fail

def factsVC : List Term → VC → VC
  | [], rest => rest
  | t :: ts, rest => if t.fixed then .need t (factsVC ts rest) else .fail

/-- An arrival at the head: nothing changed, the slots fit, and `goal` holds. -/
def arriveVC (L : Loop) (m : Method) (code : Code) (next : Term) (tally : Option Term) (goal : Term) (g : SFrame) (w : SWorld) : VC :=
  if L.loops = true ∧ w.pure = true ∧ g.method = m ∧ g.code = code ∧ g.stack.isEmpty = true ∧ g.pc = L.head then
    slotsVC next tally 0 (L.args ++ L.locals) (g.args ++ g.locals) (if g.args.length = L.args.length then factsVC L.facts (.done goal) else .fail)
  else .fail

section
variable (params : List Kind) (p : Program)

/-- Runs until the frame returns or arrives at `head` again. -/
def runToVC (head : Nat) : Nat → SFrame → SWorld → (SFrame → SWorld → VC) → (Option SVal → SWorld → VC) → VC
  | 0, _, _, _, _ => .fail
  | fuel + 1, f, w, arrive, k => match fetch f.code.instrs f.pc with
    | none => .fail
    | some (instr, next) => execVC params p f w next instr
        (fun f w => if f.pc = head then arrive f w else runToVC head fuel f w arrive k)
        (fun callee w resume made => runVC params p fuel callee w fun v w =>
          if resume.pc = head then arrive (resume.push (made.or v)) w else runToVC head fuel (resume.push (made.or v)) w arrive k)
        k (runVC params p fuel)
end

/-- The two parameters a comparison is about. -/
def Items.params (it : Items) (params : List Kind) (args : List SVal) : Option (Nat × Nat) :=
  match it.left, it.right with
  | ⟨.arg a, [], _⟩, ⟨.arg b, [], _⟩ => match params[a]?, params[b]? with
    | some (.items _ ka), some (.items _ kb) => if ka ≠ .other ∧ kb ≠ .other ∧ args[a]? = some (.loc (.arg a)) ∧ args[b]? = some (.loc (.arg b)) then some (a, b) else none
    | _, _ => none
  | _, _ => none

def sameFalse : Term := .eq .same (.lit 0)
def isNull2 (a b : Nat) : Term := .or (isNull (.arg a)) (isNull (.arg b))

/-- What the result of the comparison has to do with null and with the lengths. -/
def sameKnown (a b : Nat) : Term :=
  .and (.or sameTrue sameFalse) (.and (.or (.not (.and (isNull (.arg a)) (isNull (.arg b)))) sameTrue)
    (.and (.or (.iff (isNull (.arg a)) (isNull (.arg b))) sameFalse)
      (.or (isNull2 a b) (.or (.eq (.len (.arg a)) (.len (.arg b))) sameFalse))))

/-- The value the comparison has in the expressions of the contract. -/
def sameEntry : Ty × Option Term := (.bool, some sameTrue)

/-- After the return: no object from before changed, and the postcondition holds. -/
def returnVC (c : Contract) (p : Program) (it : Items) (args : List SVal) (r : Option SVal) (w : SWorld) : VC :=
  if w.writes.isEmpty = true ∧ it.plain p.image = true then
    observeAll c.params p args r c.observe w fun env _ => match scalarResult c.returns r with
      | some result => match translate (env ++ [sameEntry]) result c.ensures with
        | some (.bool, d, v) => .done (d.mkAnd v)
        | _ => .fail
      | none => .fail
  else .fail

/-- From the start to the first arrival, or to the return. -/
def enterLoop (c : Contract) (p : Program) (fuel : Nat) (counters : List Nat) (L : Loop) : VC :=
  match start c.params 0, p.image.method p.image.entry, c.items with
  | some (args, known), some m, [it] => match it.params c.params args with
    | none => .fail
    | some (a, b) => if it.plain p.image = false then .fail else .assume known (.assume (thisTerm m.isStatic args) (
      observeAll c.params p args none c.observe ⟨[], [], [], learn [] (thisTerm m.isStatic args) true, [], some ⟨it, a, b, counters⟩⟩ fun env w =>
        match translate (env ++ [sameEntry]) none c.requires with
        | some (.bool, d, v) => .assume (d.mkAnd v) (.assume (sameKnown a b) (
          enterVC p p.image.entry args fun f =>
            runToVC c.params p L.head fuel f { w with path := learn w.path (d.mkAnd v) true }
              (arriveVC L f.method f.code (.lit 0) none .tt) (returnVC c p it args)))
        | _ => .fail))
  | _, _, _ => .fail

/-- What has to hold of the two entries at the current position. -/
def matchedVC (params : List Kind) (p : Program) (it : Items) (a b : Nat) (w : SWorld) (k : Term → SWorld → VC) : VC :=
  if it.anyOrder = true then .assume (countTerm (.arg a) (.arg a)) (.assume (countTerm (.arg b) (.arg a))
    (k (.eq (.count (.arg a) (.arg a)) (.count (.arg b) (.arg a))) w))
  else entriesVC params p it (.arg a) (.arg b) w fun _ _ t w => k t w

def assumeAll : List Term → VC → VC
  | [], rest => rest
  | t :: ts, rest => .assume t (assumeAll ts rest)

def learnAll (path : List (Term × Bool)) : List Term → List (Term × Bool)
  | [] => path
  | t :: ts => learnAll (learn path t true) ts

/-- One pass, from any arrival to the next one or to the return. -/
def aroundLoop (c : Contract) (p : Program) (fuel : Nat) (counters : List Nat) (L : Loop) : VC :=
  match start c.params 0, p.image.method p.image.entry, assoc p.codes p.image.entry, c.items with
  | some (args, known), some m, some code, [it] => match it.params c.params args with
    | none => .fail
    | some (a, b) =>
      let run := fun (equal : Term) (w : SWorld) => runToVC c.params p L.head fuel ⟨m, code, L.args, L.locals, [], L.head⟩ w
        (arriveVC L m code (.add .index (.lit 1)) none equal) (returnVC c p it args)
      .assume known (assumeAll L.facts (.assume (.and (.le (.lit 0) .index) (.and (.lt .index (.lit 2147483648)) (.and (.le .index (.len (.arg a))) (.le .index (.len (.arg b))))))
        (.assume (lengthTerm (.arg a)) (.assume (lengthTerm (.arg b)) (.assume (sameKnown a b) (
          branch (.and (.lt .index (.len (.arg a))) (.lt .index (.len (.arg b)))) ⟨[], [], [], learnAll [] L.facts, [], some ⟨it, a, b, counters⟩⟩ fun inside w =>
            if inside then matchedVC c.params p it a b w fun equal w => .assume (.or equal sameFalse) (run equal w)
            else .assume (.or (isNull2 a b) (.or (.not (.eq (.len (.arg a)) (.len (.arg b)))) sameTrue)) (run .ff w)))))))
  | _, _, _, _ => .fail

/-! ## Runs in parts -/

def Returns (p : Program) (Q : Option Value → World → Prop) (f : Frame) (w : World) : Prop :=
  ∃ fuel v w', run p fuel f w = .returned v w' ∧ Q v w'

/-- Whole steps of one frame; a call counts as one step once it has returned. -/
inductive Reaches (p : Program) : Frame → World → Frame → World → Prop where
  | refl {f w} : Reaches p f w f w
  | next {f w f' w' g u} : step p f w = .next f' w' → Reaches p f' w' g u → Reaches p f w g u
  | call {f w c w1 r made n v w2 g u} : step p f w = .call c w1 r made → run p n c w1 = .returned v w2 →
      Reaches p (r.push (made.or v)) w2 g u → Reaches p f w g u
  | all {f w cs w1 r n v w2 g u} : step p f w = .all cs w1 r → runAll (run p n) cs w1 = .returned v w2 →
      Reaches p (r.push v) w2 g u → Reaches p f w g u

theorem Returns.of_reaches {p : Program} {Q f w g u} (h : Reaches p f w g u) (hg : Returns p Q g u) : Returns p Q f w := by
  induction h with
  | refl => exact hg
  | next hs _ ih =>
    obtain ⟨n, v, w', hr, hq⟩ := ih hg
    exact ⟨n + 1, v, w', by simp only [run, hs]; exact hr, hq⟩
  | call hs hc _ ih =>
    rename_i n _ _ _ _ _
    obtain ⟨m, v, w', hr, hq⟩ := ih hg
    refine ⟨(n + m) + 1, v, w', ?_, hq⟩
    simp only [run, hs]
    rw [run_more hc m]
    simp only
    rw [Nat.add_comm]; exact run_more hr n
  | all hs hc _ ih =>
    rename_i n _ _ _ _ _
    obtain ⟨m, v, w', hr, hq⟩ := ih hg
    refine ⟨(n + m) + 1, v, w', ?_, hq⟩
    simp only [run, hs]
    rw [runAll_more (fun _ _ _ _ h => run_more h m) _ _ _ _ hc]
    simp only
    rw [Nat.add_comm]; exact run_more hr n

/-- From every state of the invariant the frame returns with `Q`, or it reaches the invariant again with a smaller measure. -/
theorem loop_rule {p : Program} {Q : Option Value → World → Prop} (I : Nat → Frame → World → Prop)
    (body : ∀ n f w, I n f w → Returns p Q f w ∨ ∃ m g u, m < n ∧ I m g u ∧ Reaches p f w g u) :
    ∀ n f w, I n f w → Returns p Q f w := by
  intro n; induction n using Nat.strongRecOn with
  | _ n ih =>
    intro f w h
    rcases body n f w h with hr | ⟨m, g, u, hm, hi, hreach⟩
    · exact hr
    · exact .of_reaches hreach (ih m hm g u hi)

variable {E : Env}

/-! ## Arrivals -/

theorem slots_sound {next : Term} {tally : Option Term} {i : Nat} {junk : Nat → Value} (hn : E.int next = i)
    (ht : ∀ t, tally = some t → E.int t = (E.at i junk).int .tally) {rest : VC} :
    ∀ (wants gots : List SVal) (n k : Nat), AllOk E k gots → (∀ j v, gots[j]? = some v → junk (n + j) = v.den E) →
      (slotsVC next tally n wants gots rest).holds E →
      rest.holds E ∧ gots.map (SVal.den E) = wants.map (SVal.den (E.at i junk)) ∧ AllOk (E.at i junk) 0 wants
  | [], [], _, _, _, _, h => ⟨h, rfl, by intro v hv; cases hv⟩
  | [], _ :: _, _, _, _, _, h => h.elim
  | want :: wants, [], _, _, _, _, h => by simp only [slotsVC] at h; exact h.elim
  | want :: wants, got :: gots, n, k, hok, hj, h => by
    have ih := slots_sound (rest := rest) hn ht wants gots (n + 1) k hok.tail
      (fun j v hv => by have := hj (j + 1) v (by simpa using hv); rwa [show n + (j + 1) = n + 1 + j by omega] at this)
    have h0 : junk n = got.den E := by simpa using hj 0 got (by simp)
    simp only [slotsVC] at h
    split at h
    · split at h
      · rename_i e; subst e
        obtain ⟨h1, h2, h3⟩ := ih h
        exact ⟨h1, by simp only [List.map_cons, h2, SVal.den, List.cons.injEq, and_true]; exact h0.symm, AllOk.cons trivial h3⟩
      · exact h.elim
    · split at h
      · rename_i t
        obtain ⟨he, h⟩ := h
        obtain ⟨h1, h2, h3⟩ := ih (h he)
        have ht : E.int t = i := by simpa only [Env.prop, hn] using he
        have hin : In32 (i : Int) := by have := hok.head; simp only [SVal.Ok, ht] at this; exact this
        refine ⟨h1, ?_, AllOk.cons ?_ h3⟩
        · simp only [List.map_cons, h2, SVal.den, ht, List.cons.injEq, and_true]; simp only [Env.int, Env.at]
        · simp only [SVal.Ok, Env.int, Env.at]; exact hin
      · exact h.elim
    · split at h
      · rename_i t n'
        obtain ⟨he, h⟩ := h
        obtain ⟨h1, h2, h3⟩ := ih (h he)
        have he : E.int t = (E.at i junk).int .tally := by rw [← ht n' rfl]; simpa only [Env.prop] using he
        have hin : In32 ((E.at i junk).int .tally) := by have := hok.head; simp only [SVal.Ok, he] at this; exact this
        exact ⟨h1, by simp only [List.map_cons, h2, SVal.den, he], AllOk.cons hin h3⟩
      · exact h.elim
    · split at h
      · rename_i e
        obtain ⟨e1, e2⟩ := e; subst e2
        obtain ⟨h1, h2, h3⟩ := ih h
        have := sval_fixed E i junk e1 k 0
        exact ⟨h1, by simp only [List.map_cons, h2, this.1], AllOk.cons (this.2 hok.head) h3⟩
      · exact h.elim

theorem facts_sound {ts : List Term} {rest : VC} (h : (factsVC ts rest).holds E) :
    rest.holds E ∧ ∀ t ∈ ts, t.fixed = true ∧ E.prop t := by
  induction ts with
  | nil => exact ⟨h, by intro t ht; cases ht⟩
  | cons t ts ih =>
    simp only [factsVC] at h
    split at h
    · rename_i hf
      obtain ⟨h1, h2⟩ := ih (h.2 h.1)
      exact ⟨h1, fun u hu => by
        rcases List.mem_cons.mp hu with rfl | hu
        · exact ⟨hf, h.1⟩
        · exact h2 u hu⟩
    · exact h.elim

theorem assumeAll_sound {ts : List Term} {rest : VC} (h : (assumeAll ts rest).holds E) (ht : ∀ t ∈ ts, E.prop t) : rest.holds E := by
  induction ts with
  | nil => exact h
  | cons t ts ih => exact ih (h (ht t (List.mem_cons_self ..))) fun u hu => ht u (List.mem_cons_of_mem _ hu)

theorem learnAll_sound {ts : List Term} {path : List (Term × Bool)} (hp : PathOk E path) (ht : ∀ t ∈ ts, E.prop t) :
    PathOk E (learnAll path ts) := by
  induction ts generalizing path with
  | nil => exact hp
  | cons t ts ih =>
    exact ih (learn_sound hp (by simp [ht t (List.mem_cons_self ..)])) fun u hu => ht u (List.mem_cons_of_mem _ hu)

section
variable {p : Program} (hi : p.image = E.image) (hE : E.world.Ok E.image) (hR : E.RuleOk p)

include hi hE hR in
theorem runTo_sound (head fuel : Nat) {f : SFrame} {w : SWorld} {W : World} {arrive : SFrame → SWorld → VC}
    {k : Option SVal → SWorld → VC} (hr : Rep E w W) (hf : f.Ok E w.news.length)
    (h : (runToVC E.params p head fuel f w arrive k).holds E) :
    (Returns p (fun v W' => ∃ u w', v = u.map (SVal.den E) ∧ Rep E w' W' ∧ OptOk E w'.news.length u ∧ (k u w').holds E) (f.den E) W) ∨
    ∃ g w' W', Reaches p (f.den E) W (g.den E) W' ∧ Rep E w' W' ∧ g.Ok E w'.news.length ∧ (arrive g w').holds E := by
  induction fuel generalizing f w W with
  | zero => exact h.elim
  | succ fuel ih =>
    simp only [runToVC] at h
    split at h
    · exact h.elim
    rename_i instr next hfetch
    have hstep : step p (f.den E) W = exec p (f.den E) W next instr := by simp only [step, SFrame.den, hfetch]
    have := exec_sound (m := f.method) (code := f.code) (pc := f.pc) hi hE hR instr
      (fun i junk _ _ _ _ hr hf h => by
        obtain ⟨n, v, w', W', h1, h2, h3, _, h5⟩ := run_sound (E := E.at i junk) fuel hi hE (hR.at i junk) hr hf h
        exact ⟨n, v, w', W', h1, h2, h3, h5⟩) hr hf.args hf.locals hf.stack h
    generalize hs : exec p (f.den E) W next instr = s at this
    rw [hs] at hstep
    cases this with
    | next f' w' W' hr' hf' hn hk =>
      split at hk
      · exact .inr ⟨f', w', W', .next hstep .refl, hr', hf', hk⟩
      · rcases ih hr' hf' hk with h | ⟨g, w2, W2, h1, h2, h3, h4⟩
        · exact .inl (.of_reaches (.next hstep .refl) h)
        · exact .inr ⟨g, w2, W2, .next hstep h1, h2, h3, h4⟩
    | call c w' r made W' hr' hc hres hmade hn hk =>
      obtain ⟨n, v, w2, W2, h1, h2, h3, h4, h5⟩ := run_sound fuel hi hE hR hr' hc hk
      have hok : (r.push (made.or v)).Ok E w2.news.length := by
        have hr2 := hres.mono h4
        cases made with
        | some o => exact ⟨hr2.args, hr2.locals, AllOk.cons ((hmade o rfl).mono h4) hr2.stack⟩
        | none => cases v with
          | some o => exact ⟨hr2.args, hr2.locals, AllOk.cons (h3 o rfl) hr2.stack⟩
          | none => exact hr2
      have hpush : ((r.den E).push ((made.map (SVal.den E)).or (v.map (SVal.den E)))) = (r.push (made.or v)).den E := by
        rw [push_den]; cases made <;> cases v <;> rfl
      have reach {g W3} (h : Reaches p ((r.push (made.or v)).den E) W2 g W3) : Reaches p (f.den E) W g W3 :=
        .call hstep h1 (by rw [hpush]; exact h)
      split at h5
      · exact .inr ⟨_, w2, W2, reach .refl, h2, hok, h5⟩
      · rcases ih h2 hok h5 with h | ⟨g, w3, W3, h1', h2', h3', h4'⟩
        · exact .inl (.of_reaches (reach .refl) h)
        · exact .inr ⟨g, w3, W3, reach h1', h2', h3', h4'⟩
    | counted c r v w' W1 hr' hok hn hc hk =>
      obtain ⟨n, hc⟩ := hc
      have reach {g W3} (h : Reaches p ((r.push (some v)).den E) W1 g W3) : Reaches p (f.den E) W g W3 := .call hstep hc (by rw [push_den] at h; exact h)
      split at hk
      · exact .inr ⟨_, w', W1, reach .refl, hr', hok, hk⟩
      · rcases ih hr' hok hk with h | ⟨g, w3, W3, h1', h2', h3', h4'⟩
        · exact .inl (.of_reaches (reach .refl) h)
        · exact .inr ⟨g, w3, W3, reach h1', h2', h3', h4'⟩
    | all cs r v w' W1 W' hr' hok hn hc hk =>
      obtain ⟨n, hc⟩ := hc
      have reach {g W3} (h : Reaches p ((r.push (some v)).den E) W' g W3) : Reaches p (f.den E) W g W3 := .all hstep hc (by rw [push_den] at h; exact h)
      split at hk
      · exact .inr ⟨_, w', W', reach .refl, hr', hok, hk⟩
      · rcases ih hr' hok hk with h | ⟨g, w3, W3, h1', h2', h3', h4'⟩
        · exact .inl (.of_reaches (reach .refl) h)
        · exact .inr ⟨g, w3, W3, reach h1', h2', h3', h4'⟩
    | done v w' W' hr' hv hn hk =>
      exact .inl ⟨1, _, W', by simp only [run, hstep, Frame.handle], v, w', rfl, hr', hv, hk⟩
end

/-- What an arrival means. -/
theorem arrive_sound {L : Loop} {m : Method} {code : Code} {next goal : Term} {tally : Option Term} {g : SFrame} {w : SWorld} {W : World} {j : Nat}
    (hn : E.int next = j) (ht : ∀ junk t, tally = some t → E.int t = (E.at j junk).int .tally) (hr : Rep E w W) (hg : g.Ok E w.news.length)
    (h : (arriveVC L m code next tally goal g w).holds E) :
    L.loops = true ∧ W = E.world ∧ E.prop goal ∧ (∀ t ∈ L.facts, t.fixed = true ∧ E.prop t) ∧ ∃ junk,
      g.den E = (SFrame.mk m code L.args L.locals [] L.head).den (E.at j junk) ∧ (SFrame.mk m code L.args L.locals [] L.head).Ok (E.at j junk) 0 := by
  unfold arriveVC at h
  split at h
  case isFalse => exact h.elim
  rename_i hc
  obtain ⟨h0, h1, h2, h3, h4, h5⟩ := hc
  let J' : Nat → Value := fun n => (((g.args ++ g.locals)[n]?).map (SVal.den E)).getD (.code 0)
  have hgs : AllOk E w.news.length (g.args ++ g.locals) := fun v hv => (List.mem_append.mp hv).elim (hg.args v) (hg.locals v)
  obtain ⟨h, hd, ho⟩ := slots_sound (junk := J') hn (ht J') _ _ 0 _ hgs (fun j v hv => by simp [J', hv]) h
  split at h
  case isFalse => exact h.elim
  rename_i hlen
  obtain ⟨hgoal, hfacts⟩ := facts_sound h
  refine ⟨h0, pure_world hr h1, hgoal, hfacts, J', ?_, fun v hv => ho v (List.mem_append_left _ hv), fun v hv => ho v (List.mem_append_right _ hv),
    by intro v hv; cases hv⟩
  have hd' : g.args.map (SVal.den E) ++ g.locals.map (SVal.den E) = L.args.map (SVal.den (E.at j J')) ++ L.locals.map (SVal.den (E.at j J')) := by
    rw [← List.map_append, ← List.map_append]; exact hd
  obtain ⟨e1, e2⟩ := List.append_inj hd' (by simp [hlen])
  simp only [List.isEmpty_iff] at h4
  simp only [SFrame.den, h2, h3, h4, h5, e1, e2, List.map_nil]

/-! ## The comparison -/

/-- All entries before this position are the same. -/
def Env.Before (E : Env) (it : Items) (a b n : Nat) : Prop :=
  ∀ (k : Nat) x y, k < n → (E.items (E.loc (.arg a)))[k]? = some x → (E.items (E.loc (.arg b)))[k]? = some y →
    E.matched it (E.items (E.loc (.arg a))) (E.items (E.loc (.arg b))) x y = true

theorem compares_true {it : Items} {a b n : Nat} (hn : (E.items (E.loc (.arg a))).length ≤ n) (h : E.Before it a b n)
    (ha : E.loc (.arg a) ≠ none) (hb : E.loc (.arg b) ≠ none) (hl : (E.items (E.loc (.arg a))).length = (E.items (E.loc (.arg b))).length) :
    E.compares it a b = true := by
  unfold Env.compares
  split
  · rfl
  · simp only [Bool.and_eq_true, List.all_eq_true]
    refine ⟨by simp [hl], ?_⟩
    intro e he
    obtain ⟨k, hk⟩ := List.mem_iff_getElem?.mp he
    obtain ⟨h1, h2⟩ := List.getElem?_zip_eq_some.mp hk
    have := (List.getElem?_eq_some_iff.mp h1).1
    exact h k _ _ (by omega) h1 h2
  · rename_i h1 h2
    cases hx : E.loc (.arg a) with
    | none => exact (ha hx).elim
    | some x => cases hy : E.loc (.arg b) with
      | none => exact (hb hy).elim
      | some y => exact (h2 _ _ hx hy).elim

theorem compares_false {it : Items} {a b k : Nat} {x y : Value} (hx : (E.items (E.loc (.arg a)))[k]? = some x)
    (hy : (E.items (E.loc (.arg b)))[k]? = some y) (h : E.matched it (E.items (E.loc (.arg a))) (E.items (E.loc (.arg b))) x y = false) : E.compares it a b = false := by
  unfold Env.compares
  split
  · rename_i h1 _; rw [h1] at hx; simp [Env.items] at hx
  · rw [Bool.and_eq_false_iff]; right
    rw [List.all_eq_false]
    exact ⟨(x, y), List.mem_iff_getElem?.mpr ⟨k, List.getElem?_zip_eq_some.mpr ⟨hx, hy⟩⟩, by simp [h]⟩
  · rfl

theorem prop_same : (E.prop sameTrue ↔ E.same = true) ∧ (E.prop sameFalse ↔ E.same = false) := by
  constructor <;> simp only [sameTrue, sameFalse, Env.prop, Env.int] <;> cases E.same <;> simp

theorem sameKnown_holds {it : Items} {a b : Nat} (h : E.same = E.compares it a b) : E.prop (sameKnown a b) := by
  simp only [sameKnown, isNull2, Env.prop, isNull_iff, prop_same, h]
  refine ⟨by cases E.compares it a b <;> simp, ?_⟩
  unfold Env.compares
  cases hx : E.loc (.arg a) <;> cases hy : E.loc (.arg b) <;> simp [Env.int, hx, hy]
  rename_i x y
  by_cases hl : (E.items (some x)).length = (E.items (some y)).length
  · exact .inl (by rw [hl])
  · exact .inr fun h => (hl h).elim

theorem params_spec {it : Items} {ks : List Kind} {args : List SVal} {a b : Nat} (h : it.params ks args = some (a, b)) :
    ∃ o o' la lb ka kb, it.left = ⟨.arg a, [], o⟩ ∧ it.right = ⟨.arg b, [], o'⟩ ∧ ks[a]? = some (.items la ka) ∧ ks[b]? = some (.items lb kb) ∧
      ka ≠ .other ∧ kb ≠ .other ∧
      args[a]? = some (.loc (.arg a)) ∧ args[b]? = some (.loc (.arg b)) := by
  unfold Items.params at h
  split at h
  · rename_i h1 h2
    split at h
    · rename_i h3 h4
      split at h
      · rename_i h5; cases h; exact ⟨_, _, _, _, _, _, h1, h2, h3, h4, h5.1, h5.2.1, h5.2.2.1, h5.2.2.2⟩
      · cases h
    · cases h
  · cases h

theorem zip_all_fst {α β : Type} (f : α → Bool) : ∀ (xs : List α) (ys : List β), xs.length = ys.length →
    ((xs.zip ys).all fun e => f e.1) = xs.all f
  | [], _, _ => rfl
  | x :: xs, [], h => by simp at h
  | x :: xs, y :: ys, h => by
    simp only [List.zip_cons_cons, List.all_cons, zip_all_fst f xs ys (by simpa using h)]

theorem all_congr {α : Type} {f g : α → Bool} : ∀ (xs : List α), (∀ x ∈ xs, f x = g x) → xs.all f = xs.all g
  | [], _ => rfl
  | x :: xs, h => by
    simp only [List.all_cons, h x (List.mem_cons_self ..), all_congr xs fun y hy => h y (List.mem_cons_of_mem _ hy)]

/-- The comparison of the rule is the comparison on the start, in every later heap without changes. -/
theorem items_read (hE : E.world.Ok E.image) {w : SWorld} {W : World} (hr : Rep E w W) (hw : w.writes = []) {it : Items}
    (hplain : it.plain E.image = true) {args : List SVal} {a b : Nat} (hp : it.params E.params args = some (a, b))
    (ha : AllOk E 0 args) (r : Option Value) :
    it.read E.image ⟨args.map (SVal.den E), E.world.heap, W.heap, r⟩ = .bool (E.compares it a b) := by
  obtain ⟨o, o', la, lb, ka, kb, h1, h2, h3, h4, hka, hkb, h5, h6⟩ := params_spec hp
  have ga := (ha.get h5).2 la ka (by simp only [locItems, h3])
  have gb := (ha.get h6).2 lb kb (by simp only [locItems, h4])
  have pa : it.left.at E.image ⟨args.map (SVal.den E), E.world.heap, W.heap, r⟩ = some (.ref (E.loc (.arg a))) := by
    simp only [h1, Place.at, List.getElem?_map, h5, Option.map_some, deref, SVal.den]
  have pb : it.right.at E.image ⟨args.map (SVal.den E), E.world.heap, W.heap, r⟩ = some (.ref (E.loc (.arg b))) := by
    simp only [h2, Place.at, List.getElem?_map, h6, Option.map_some, deref, SVal.den]
  unfold Items.read Env.compares
  rw [pa, pb]
  cases hx : E.loc (.arg a) with
  | none => cases hy : E.loc (.arg b) <;> rfl
  | some x => cases hy : E.loc (.arg b) with
    | none => rfl
    | some y =>
      obtain ⟨xs, hxs⟩ := ga x hx
      obtain ⟨ys, hys⟩ := gb y hy
      have gx (q : Bool) : (if q = true then E.world.heap else W.heap)[x]? = some (.items la ka xs) := by
        cases q
        · exact hr.arrays x _ _ _ hxs
        · exact hxs
      have gy (q : Bool) : (if q = true then E.world.heap else W.heap)[y]? = some (.items lb kb ys) := by
        cases q
        · exact hr.arrays y _ _ _ hys
        · exact hys
      have kx : ∀ v ∈ xs, E.Known v := fun v hv => known_of_kind ((hE.arrays x _ _ xs hxs).2 v hv) hka
      have ky : ∀ v ∈ ys, E.Known v := fun v hv => known_of_kind ((hE.arrays y _ _ ys hys).2 v hv) hkb
      have later {u v : Value} (hu : E.Known u) (hv : E.Known v) := entries_later hE hr hw hplain hu hv (args.map (SVal.den E)) r
      simp only [gx, gy, items_eq rfl hxs, items_eq rfl hys]
      by_cases hl : xs.length = ys.length
      · congr 1
        rw [show (xs.length == ys.length) = true by simp [hl], Bool.true_and, Bool.true_and]
        unfold Env.matched
        split
        · rw [zip_all_fst (fun v => xs.countP (E.entries it · v) == ys.countP (E.entries it · v)) xs ys hl]
          refine all_congr xs fun v hv => ?_
          rw [List.countP_congr (l := xs) (q := (E.entries it · v)) (fun u hu => by rw [later (kx u hu) (kx v hv)]),
            List.countP_congr (l := ys) (q := (E.entries it · v)) (fun u hu => by rw [later (ky u hu) (kx v hv)])]
        · refine all_congr _ fun e he => ?_
          have := List.of_mem_zip he
          exact later (kx _ this.1) (ky _ this.2)
      · rw [show (xs.length == ys.length) = false by simp [hl], Bool.false_and, Bool.false_and]

section
variable {p : Program} (hi : p.image = E.image) (hE : E.world.Ok E.image)

theorem EnvRep.append {xs ys : List (Ty × Option Term)} {vs us : List Val} (h : EnvRep E xs vs) (h' : EnvRep E ys us) :
    EnvRep E (xs ++ ys) (vs ++ us) := by
  induction h with
  | nil => exact h'
  | cons h _ ih => exact .cons h ih

theorem entry_rep {it : Items} {a b : Nat} (h : E.same = E.compares it a b) : EnvRep E [sameEntry] [.bool (E.compares it a b)] :=
  .cons ⟨_, rfl, by rw [prop_same.1, h]⟩ .nil

include hi hE in
/-- What the return has to show gives the postcondition. -/
theorem returnVC_sound {c : Contract} {it : Items} {args : List SVal} {a b : Nat} {r : Option SVal} {w : SWorld} {W : World}
    (hc : c.items = [it]) (hcp : c.params = E.params) (hp : it.params c.params args = some (a, b)) (hs : E.same = E.compares it a b)
    (hr : Rep E w W) (hok : ∀ n, AllOk E n args) (hro : OptOk E w.news.length r) (h : (returnVC c p it args r w).holds E) :
    Selvage.Holds (c.read p.image ⟨args.map (SVal.den E), E.world.heap, W.heap, r.map (SVal.den E)⟩) (resultVal c.returns (r.map (SVal.den E))) c.ensures := by
  unfold returnVC at h
  split at h
  case isFalse => exact h.elim
  rename_i hcond
  obtain ⟨hw, hplain⟩ := hcond
  rw [hcp] at h hp
  obtain ⟨env, w', _, _, h, henv⟩ := observeAll_sound hi hE hr (hok _) hro h
  split at h
  case h_2 => exact h.elim
  rename_i t ht
  split at h
  case h_2 => exact h.elim
  rename_i d v htr
  have hread : EnvRep E (env ++ [sameEntry]) (c.read p.image ⟨args.map (SVal.den E), E.world.heap, W.heap, r.map (SVal.den E)⟩) := by
    simp only [Contract.read, hc, List.map_cons, List.map_nil, hi]
    refine henv.append ?_
    rw [items_read hE hr (by simpa using hw) (hi ▸ hplain) hp (hok 0)]
    exact entry_rep hs
  have hm := translate_sound hread (scalar_sound hro ht) c.ensures htr
  have hfin := (prop_mkAnd E _ _).mp h
  obtain ⟨x, hx, b, rfl, hb⟩ := hm.1 hfin.1
  unfold Selvage.Holds
  rw [hx, hb.mpr hfin.2]

include hi hE in
theorem matchedVC_sound {it : Items} {a b : Nat} {w : SWorld} {k : Term → SWorld → VC} (hr : Rep E w E.world)
    (heq : E.equal = E.entries it) (hka : E.Knows (.arg a)) (hkb : E.Knows (.arg b))
    (ma : ∀ r, E.loc (.arg a) = some r → (E.items (some r)).length ≤ 0x7FFFFFC7) (mb : ∀ r, E.loc (.arg b) = some r → (E.items (some r)).length ≤ 0x7FFFFFC7)
    (ha : E.index < (E.items (E.loc (.arg a))).length) (hb : E.index < (E.items (E.loc (.arg b))).length)
    (h : (matchedVC E.params p it a b w k).holds E) :
    ∃ t w' x y, (E.items (E.loc (.arg a)))[E.index]? = some x ∧ (E.items (E.loc (.arg b)))[E.index]? = some y ∧
      (E.prop t ↔ E.matched it (E.items (E.loc (.arg a))) (E.items (E.loc (.arg b))) x y = true) ∧ w.Same w' ∧ Rep E w' E.world ∧ (k t w').holds E := by
  unfold matchedVC at h
  split at h
  · rename_i horder
    have gx := List.getElem?_eq_getElem ha
    have gy := List.getElem?_eq_getElem hb
    have bound (l : Nat) (m : ∀ r, E.loc (.arg l) = some r → (E.items (some r)).length ≤ 0x7FFFFFC7) : E.prop (countTerm (.arg l) (.arg a)) := by
      have h1 : E.int (.count (.arg l) (.arg a)) = ((E.items (E.loc (.arg l))).countP (E.equal · (((E.items (E.loc (.arg a)))[E.index]?).getD (.code 0))) : Nat) := by
        simp only [Env.int]
      have h2 := List.countP_le_length (p := (E.equal · (((E.items (E.loc (.arg a)))[E.index]?).getD (.code 0)))) (l := E.items (E.loc (.arg l)))
      have h3 : (E.items (E.loc (.arg l))).length ≤ 0x7FFFFFC7 := by
        cases hq : E.loc (.arg l) with
        | none => simp [Env.items]
        | some r => exact m r hq
      have e0 : E.int (.lit 0) = 0 := by simp only [Env.int]
      have e1 : E.int (.lit 0x7FFFFFC7) = 0x7FFFFFC7 := by simp only [Env.int]
      simp only [countTerm, Env.prop, h1, e0, e1]; omega
    refine ⟨_, w, _, _, gx, gy, ?_, .refl w, hr, h (bound a ma) (bound b mb)⟩
    unfold Env.matched
    rw [horder]
    simp only [Env.prop, ite_true, beq_iff_eq, ← heq]
    simp only [Env.int, gx, Option.getD_some]
    omega
  · rename_i horder
    obtain ⟨x, y, t, w', gx, gy, _, _, ht, h1, h2, h3⟩ := entriesVC_sound hi hE hr hka hkb ha hb h
    refine ⟨t, w', _, _, gx, gy, ?_, h1, h2, h3⟩
    unfold Env.matched
    rw [ht]; simp only [horder]; exact Iff.rfl
end

/-! ## The rule -/

/-- The method counts from every start. -/
def Items.Counted (it : Items) (p : Program) (t : Nat) : Prop :=
  ∀ W : World, W.Ok p.image → Counts p W (fun x y => it.entries p.image ⟨[], W.heap, W.heap, none⟩ x y) t

theorem loop_sound {c : Contract} {p : Program} (fuel : Nat) (counters : List Nat) (L : Loop)
    (counted : ∀ it ∈ c.items, ∀ t ∈ counters, it.Counted p t)
    (enter : ∀ E, (enterLoop c p fuel counters L).holds E) (around : L.loops = true → ∀ E, (aroundLoop c p fuel counters L).holds E) : Holds c p := by
  intro args W hW hA hthis hreq
  have h := enter
  unfold enterLoop at h
  split at h
  case h_2 => exact (h ⟨p.image, [], [], W, 0, fun _ => .code 0, false, fun _ _ => false, none⟩).elim
  rename_i vs known m it hstart hm hitems
  split at h
  · exact (h ⟨p.image, [], [], W, 0, fun _ => .code 0, false, fun _ _ => false, none⟩).elim
  rename_i a b hpar
  split at h
  · exact (h ⟨p.image, [], [], W, 0, fun _ => .code 0, false, fun _ _ => false, none⟩).elim
  rename_i hplain
  replace hplain : it.plain p.image = true := by simpa using hplain
  -- The start, at any position.
  let E0 : Env := { image := p.image, params := c.params, args := args, world := W }
  let S : Bool := E0.compares it a b
  let R : Option Compared := some ⟨it, a, b, counters⟩
  let E : Nat → (Nat → Value) → Env := fun i J => { image := p.image, params := c.params, args := args, world := W, index := i, junk := J, same := S, equal := E0.entries it, rule := R }
  have hs (i J) : (E i J).same = (E i J).compares it a b := rfl
  have facts0 (i J) := start_sound (E := E i J) hA hstart
  have hden (i J) : vs.map (SVal.den (E i J)) = args := (facts0 i J).2.1
  have hok (i J) := (facts0 i J).2.2
  obtain ⟨o, o', la, lb, ka, kb, _, _, hpa, hpb, _, _, hga, hgb⟩ := params_spec hpar
  have arrA (i J) : (E i J).Knows (.arg a) := (hok i J 0).get hga
  have arrB (i J) : (E i J).Knows (.arg b) := (hok i J 0).get hgb
  have hR (i J) : (E i J).RuleOk p := fun r hr => by
    cases hr
    exact ⟨rfl, arrA i J, rfl, fun t ht => counted it (by rw [hitems]; exact List.mem_cons_self ..) t ht W hW⟩
  have post (i J) {r w' W'} (hr : Rep (E i J) w' W') (hro : OptOk (E i J) w'.news.length r)
      (h : (returnVC c p it vs r w').holds (E i J)) :
      Selvage.Holds (c.read p.image ⟨args, W.heap, W'.heap, r.map (SVal.den (E i J))⟩) (resultVal c.returns (r.map (SVal.den (E i J)))) c.ensures := by
    have := returnVC_sound (E := E i J) rfl hW hitems rfl hpar (hs i J) hr (hok i J) hro h
    rw [hden] at this; exact this
  let Q : Option Value → World → Prop := fun v W' => Selvage.Holds (c.read p.image ⟨args, W.heap, W'.heap, v⟩) (resultVal c.returns v) c.ensures
  -- The way to the loop.
  let F := E 0 fun _ => .code 0
  replace h := h F
  replace h := h (facts0 0 _).1
  have htrue : F.prop (thisTerm m.isStatic vs) := by
    unfold thisTerm
    split
    · split
      · simp [Env.prop]
      · rename_i l rest hs
        simp only [Env.prop, isNull_iff]
        intro hl
        have := hthis (by simp [hm, hs])
        rw [← hden 0 fun _ => .code 0] at this
        exact this (by simp only [List.map_cons, List.head?_cons, SVal.den]; rw [hl])
    · simp [Env.prop]
  replace h := h htrue
  have hp0 : PathOk F (learn [] (thisTerm m.isStatic vs) true) := learn_sound (by intro e he; cases he) (by simpa using htrue)
  obtain ⟨env, w1, hs1, hr1, h, henv⟩ := observeAll_sound (E := F) rfl hW (result := none) (initial_rep hp0 (fun _ h => h)) (hok 0 _ _) (by intro u hu; cases hu) h
  split at h
  case h_2 => exact h.elim
  rename_i d v htr
  have hread : EnvRep F (env ++ [sameEntry]) (c.read p.image ⟨args, W.heap, W.heap, none⟩) := by
    simp only [Contract.read, hitems, List.map_cons, List.map_nil]
    simp only [viewOf] at henv
    rw [hden] at henv
    refine henv.append ?_
    have := items_read (E := F) hW hr1 hs1.writes hplain hpar (hok 0 _ 0) none
    rw [hden] at this
    simp only [show F.image = p.image from rfl, show F.world = W from rfl] at this
    rw [this]; exact entry_rep (hs 0 _)
  have hmeans := translate_sound (r := none) hread (by intro ty t h; cases h) c.requires htr
  have hdv : F.prop (d.mkAnd v) := by
    unfold Selvage.Holds at hreq
    by_cases hd : F.prop d
    · obtain ⟨x, hx, b, rfl, hb⟩ := hmeans.1 hd
      rw [hreq] at hx; cases hx
      simp [hd, ← hb]
    · obtain ⟨e, he⟩ := hmeans.2 hd
      rw [hreq] at he; cases he
  replace h := h hdv (sameKnown_holds (hs 0 _))
  obtain ⟨f, hf, hfok, h⟩ := enterVC_sound (hok 0 _ w1.news.length) h
  rw [hden] at hf
  have hs2 : w1.Same { w1 with path := learn w1.path (d.mkAnd v) true } := ⟨rfl, rfl, rfl, rfl⟩
  have hr2 := hr1.same hs2 (learn_sound hr1.path (by simpa using hdv))
  suffices hret : Returns p Q (f.den F) W by
    obtain ⟨n, r, W', hrun, hq⟩ := hret
    exact ⟨f.den F, n, r, W', hf, hrun, hq⟩
  -- What an arrival means.
  have arrival (i J) {j : Nat} {next goal : Term} {m' : Method} {code : Code} {g : SFrame} {w' : SWorld} {W' : World}
      (hn : (E i J).int next = j) (hr : Rep (E i J) w' W') (hg : g.Ok (E i J) w'.news.length)
      (h : (arriveVC L m' code next none goal g w').holds (E i J)) :
      L.loops = true ∧ W' = W ∧ (E i J).prop goal ∧ (∀ t ∈ L.facts, t.fixed = true ∧ (E i J).prop t) ∧ ∃ J', g.den (E i J) = (SFrame.mk m' code L.args L.locals [] L.head).den (E j J') ∧
        (SFrame.mk m' code L.args L.locals [] L.head).Ok (E j J') 0 := by
    exact arrive_sound (E := E i J) (j := j) hn (by intro _ t h; cases h) hr hg h
  have before (i J n) : (E i J).Before it a b n ↔ F.Before it a b n := Iff.rfl
  -- The loop.
  have hloop : L.loops = true → ∀ code, assoc p.codes p.image.entry = some code → ∀ n (g : Frame) (u : World),
      (∃ i J, u = W ∧ g = (SFrame.mk m code L.args L.locals [] L.head).den (E i J) ∧ (SFrame.mk m code L.args L.locals [] L.head).Ok (E i J) 0 ∧
        i < 2147483648 ∧ (i ≤ (F.items (F.loc (.arg a))).length ∧ i ≤ (F.items (F.loc (.arg b))).length) ∧ (∀ t ∈ L.facts, (E i J).prop t) ∧ F.Before it a b i ∧ n = (F.items (F.loc (.arg a))).length - i) → Returns p Q g u := by
    intro hl code hcode
    refine loop_rule _ ?_
    rintro n g u ⟨i, J, rfl, rfl, hfr, hlt, ⟨hia, hib⟩, hfacts, hbef, rfl⟩
    have h := around hl (E i J)
    unfold aroundLoop at h
    rw [hstart, hm, hcode, hitems] at h
    simp only [hpar] at h
    replace h := assumeAll_sound (h (facts0 i J).1) hfacts
    have short (n : Nat) (l : Bool) (k : Kind) (hk : (E i J).Knows (.arg n)) (hp : c.params[n]? = some (.items l k)) :
        ∀ r, (E i J).loc (.arg n) = some r → ((E i J).items (some r)).length ≤ 0x7FFFFFC7 := by
      intro r hq
      obtain ⟨xs, hxs⟩ := hk.2 l k (by simp only [locItems]; rw [show (E i J).params = c.params from rfl, hp]) r hq
      rw [items_eq rfl hxs]; exact (hW.arrays r l k xs hxs).1
    have lens (n : Nat) (l : Bool) (k : Kind) (hk : (E i J).Knows (.arg n)) (hp : c.params[n]? = some (.items l k)) : (E i J).prop (lengthTerm (.arg n)) := by
      have : (((E i J).items ((E i J).loc (.arg n))).length : Int) ≤ 0x7FFFFFC7 := by
        cases hq : (E i J).loc (.arg n) with
        | none => exact Int.le_of_lt (by show ((0 : Nat) : Int) < _; omega)
        | some r => exact Int.ofNat_le.mpr (short n l k hk hp r hq)
      simp only [lengthTerm, Env.prop]; simp only [Env.int]; omega
    replace h := h (by simp only [Env.prop]; simp only [Env.int]; have e1 : (E i J).index = i := rfl; have e2 : (E i J).items ((E i J).loc (.arg a)) = F.items (F.loc (.arg a)) := rfl; have e3 : (E i J).items ((E i J).loc (.arg b)) = F.items (F.loc (.arg b)) := rfl; rw [e1, e2, e3]; omega) (lens a la ka (arrA i J) hpa) (lens b lb kb (arrB i J) hpb) (sameKnown_holds (hs i J))
    have hp1 : PathOk (E i J) (learnAll [] L.facts) := learnAll_sound (by intro e he; cases he) hfacts
    obtain ⟨inside, w2, hsame, hpath, hb, h⟩ := branch_sound hp1 h
    have hr3 : Rep (E i J) w2 u := (initial_rep hp1 (fun _ h => h)).same hsame hpath
    have hfr' : (SFrame.mk m code L.args L.locals [] L.head).Ok (E i J) w2.news.length := by rw [hsame.news]; exact hfr
    simp only [Env.prop] at hb
    simp only [Env.int] at hb
    have finish {goal : Term} {w3 : SWorld} (hr : Rep (E i J) w3 u) (hf : (SFrame.mk m code L.args L.locals [] L.head).Ok (E i J) w3.news.length)
        (hstep : (E i J).prop goal → i < (F.items (F.loc (.arg a))).length ∧ i < (F.items (F.loc (.arg b))).length ∧ i < 2147483647 ∧ F.Before it a b (i + 1))
        (h : (runToVC c.params p L.head fuel ⟨m, code, L.args, L.locals, [], L.head⟩ w3
          (arriveVC L m code (.add .index (.lit 1)) none goal) (returnVC c p it vs)).holds (E i J)) :
        Returns p Q ((SFrame.mk m code L.args L.locals [] L.head).den (E i J)) u ∨ ∃ m' g' u', m' < (F.items (F.loc (.arg a))).length - i ∧
          (∃ i' J', u' = u ∧ g' = (SFrame.mk m code L.args L.locals [] L.head).den (E i' J') ∧ (SFrame.mk m code L.args L.locals [] L.head).Ok (E i' J') 0 ∧
            i' < 2147483648 ∧ (i' ≤ (F.items (F.loc (.arg a))).length ∧ i' ≤ (F.items (F.loc (.arg b))).length) ∧ (∀ t ∈ L.facts, (E i' J').prop t) ∧ F.Before it a b i' ∧ m' = (F.items (F.loc (.arg a))).length - i') ∧
          Reaches p ((SFrame.mk m code L.args L.locals [] L.head).den (E i J)) u g' u' := by
      rcases runTo_sound (E := E i J) rfl hW (hR i J) L.head fuel hr hf h with ⟨n, r, W', hrun, r', w', rfl, hr', hro, hk⟩ | ⟨g, w', W', hreach, hr', hg, hk⟩
      · exact .inl ⟨n, _, W', hrun, post i J hr' hro hk⟩
      · right
        obtain ⟨_, rfl, hgoal, hfacts', J', hden', hok'⟩ := arrival i J (j := i + 1) (by simp only [Env.int]; simp [E]) hr' hg hk
        obtain ⟨s1, s1', s2, s3⟩ := hstep hgoal
        refine ⟨_, _, _, ?_, ⟨i + 1, J', rfl, hden', hok', by omega, ⟨by omega, by omega⟩, fun t ht => ?_, s3, rfl⟩, hreach⟩
        · omega
        · exact (term_fixed (E i J) (i + 1) J' t (hfacts' t ht).1).2.mpr (hfacts' t ht).2
    cases inside
    · have hout : ¬ (i < (F.items (F.loc (.arg a))).length ∧ i < (F.items (F.loc (.arg b))).length) := by
        intro ⟨h1, h2⟩
        have := hb.mpr ⟨by exact_mod_cast h1, by exact_mod_cast h2⟩
        cases this
      refine finish hr3 hfr' (fun h => by simp [Env.prop] at h) (h ?_)
      simp only [isNull2, Env.prop, isNull_iff, prop_same.1]
      by_cases ha : (E i J).loc (.arg a) = none
      · exact .inl (.inl ha)
      by_cases hb' : (E i J).loc (.arg b) = none
      · exact .inl (.inr hb')
      by_cases hl : (F.items (F.loc (.arg a))).length = (F.items (F.loc (.arg b))).length
      · exact .inr (.inr (compares_true (E := F) (n := i) (by omega) hbef ha hb' hl))
      · refine .inr (.inl ?_)
        simp only [Env.int]; intro h; exact hl (by exact_mod_cast h)
    · obtain ⟨h1, h2⟩ := hb.mp rfl
      have h1 : i < (F.items (F.loc (.arg a))).length := by exact_mod_cast h1
      have h2 : i < (F.items (F.loc (.arg b))).length := by exact_mod_cast h2
      simp only [ite_true] at h
      obtain ⟨t, w3, x, y, gx, gy, ht, hsame', hr4, h⟩ := matchedVC_sound (E := E i J) rfl hW hr3 rfl (arrA i J) (arrB i J) (short a la ka (arrA i J) hpa) (short b lb kb (arrB i J) hpb) h1 h2 h
      refine finish hr4 (by rw [hsame'.news]; exact hfr') (fun hg => ⟨h1, h2, ?_, ?_⟩) (h ?_)
      · have := lens a la ka (arrA i J) hpa
        simp only [lengthTerm, Env.prop] at this
        simp only [Env.int] at this
        have : ((F.items (F.loc (.arg a))).length : Int) ≤ 2147483591 := this.2
        omega
      · intro k x' y' hk hx hy
        by_cases hki : k < i
        · exact hbef k x' y' hki hx hy
        · obtain rfl : k = i := by omega
          have e1 := gx.symm.trans hx; have e2 := gy.symm.trans hy
          cases e1; cases e2; exact ht.mp hg
      · simp only [Env.prop, prop_same.2]
        cases he : (E i J).matched it ((E i J).items ((E i J).loc (.arg a))) ((E i J).items ((E i J).loc (.arg b))) x y with
        | true => exact .inl (ht.mpr he)
        | false => exact .inr (compares_false (E := E i J) gx gy he)
  -- Both parts together.
  rcases runTo_sound (E := F) rfl hW (hR 0 _) L.head fuel hr2 hfok h with ⟨n, r, W', hrun, r', w', rfl, hr', hro, hk⟩ | ⟨g, w', W', hreach, hr', hg, hk⟩
  · exact ⟨n, _, W', hrun, post 0 _ hr' hro hk⟩
  · obtain ⟨hl, rfl, _, hfacts', J', hden', hok'⟩ := arrival 0 _ (j := 0) (by simp [Env.int]) hr' hg hk
    have hfm : f.method = m ∧ assoc p.codes p.image.entry = some f.code := by
      simp only [Selvage.Program.enter] at hf
      split at hf
      · rename_i m' code h1 h2
        split at hf
        · simp only [Option.some.injEq, SFrame.den, Frame.mk.injEq] at hf
          rw [hm] at h1; cases h1
          exact ⟨hf.1.symm, by rw [h2, hf.2.1]⟩
        · cases hf
      · cases hf
    rw [hfm.1] at hden' hok'
    refine .of_reaches hreach (hloop hl _ hfm.2 _ _ _ ⟨0, J', rfl, hden', hok', by omega, ⟨Nat.zero_le _, Nat.zero_le _⟩, fun t ht => ?_, fun k _ _ hk => absurd hk (by omega), rfl⟩)
    exact (term_fixed F 0 J' t (hfacts' t ht).1).2.mpr (hfacts' t ht).2

theorem loop_obligation {c : Contract} {body : Image} (p : Program) (fuel : Nat) (counters : List Nat) (L : Loop) (hload : load body = some p)
    (hvalid : p.valid = true)
    (htypes : (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true)
    (counted : ∀ it ∈ c.items, ∀ t ∈ counters, it.Counted p t)
    (enter : ∀ E, (enterLoop c p fuel counters L).holds E) (around : L.loops = true → ∀ E, (aroundLoop c p fuel counters L).holds E) : c.Obligation body :=
  ⟨p, hload, hvalid, htypes, loop_sound fuel counters L counted enter around⟩

end Selvage.Program
